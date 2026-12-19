using MICE.Nintendo.Loaders;
using System;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/MMC5
    // Nintendo MMC5 (Castlevania III, Just Breed, Laser Invasion, Koei games). CPU registers at $5000-$5FFF:
    // - $5000-$5015: sound (see MMC5Audio).
    // - $5100: PRG mode. 0: one 32KB bank ($5117). 1: 16KB banks $5115, $5117. 2: 16KB $5115, 8KB $5116, 8KB $5117.
    //   3: 8KB banks $5114-$5117. $5113 is the 8KB PRG-RAM bank at $6000; in $5114-$5116 bit 7 picks ROM (1) or RAM (0).
    // - $5101: CHR mode (0: 8KB, 1: 4KB, 2: 2KB, 3: 1KB banks). $5120-$5127 are the "A" banks and $5128-$512B the "B"
    //   banks; $5130 gives the upper bank bits, latched when a bank register is written. With 8x16 sprites the PPU's
    //   sprite fetches use A and its background fetches use B; with 8x8 sprites everything uses A, and outside rendering
    //   the set written last is used.
    // - $5102/$5103: PRG-RAM writes are allowed only while $5102 = 2 and $5103 = 1.
    // - $5104: ExRAM (1KB) mode. 0: extra nametable. 1: extended attributes (each background tile gets its own 4KB CHR
    //   bank and palette from ExRAM). 2: plain RAM. 3: read-only RAM.
    // - $5105: nametable mapping, two bits per nametable: 0/1 = nametable RAM page, 2 = ExRAM, 3 = fill mode.
    // - $5106/$5107: fill-mode tile and attribute.
    // - $5200-$5202: vertical split (bit 7 enable, bit 6 right side, bits 0-4 tile column; scroll; 4KB CHR bank).
    // - $5203: IRQ scanline. $5204: write bit 7 = IRQ enable; read bit 7 = IRQ pending (cleared by the read), bit 6 =
    //   in-frame.
    // - $5205/$5206: 8x8 multiplier; reads give the 16-bit product.
    // - $5C00-$5FFF: ExRAM, readable in modes 2 and 3, writable in modes 0-2 (in modes 0 and 1 only while rendering).
    // The MMC5 can't see the PPU's registers' effects directly, so it watches: it snoops CPU writes to $2000/$2001 for the
    // sprite size and rendering, and it finds scanlines by the PPU latching the same nametable address three times in a
    // row (which only the fetches at the end of a line and the start of the next one do). When the PPU stops reading for
    // a few CPU cycles, or the CPU fetches the NMI vector, it leaves the "in frame" state.
    [Mapper(MemoryMapperIds.MMC5)]
    public partial class MMC5 : BankedMapper
    {
        private readonly MMC5Audio audio = new MMC5Audio();
        private readonly byte[] exRAM = new byte[0x400];

        // PRG.
        private int programMode = 3;
        private readonly int[] programRegisters = { 0, 0, 0, 0, 0xFF };
        private int programRAMProtect1;
        private int programRAMProtect2;

        // The five 8KB CPU windows ($6000, $8000, $A000, $C000, $E000): RAM or ROM, and where.
        private readonly bool[] isWindowRAM = new bool[5];
        private readonly int[] windowOffsets = new int[5];

        // CHR.
        private int characterMode = 3;
        private readonly int[] characterRegisters = new int[12];
        private int characterUpperBits;
        private bool wasBSetWrittenLast;
        private readonly int[] characterOffsetsA = new int[8];
        private readonly int[] characterOffsetsB = new int[8];

        // Nametables and ExRAM.
        private int exRAMMode;
        private int nametableMapping;
        private byte fillTile;
        private byte fillAttribute;

        // Split screen.
        private int splitControl;
        private int splitScroll;
        private int splitBank;

        // PPU state seen by snooping.
        private bool isLargeSprites;
        private bool isRenderingEnabled;

        // Scanline detection and IRQ.
        private int lastPPUReadAddress = -1;
        private int sameReadCount;
        private int cyclesSincePPURead;
        private bool isInFrame;
        private int scanlineCounter;
        private int irqScanline;
        private bool isIRQEnabled;
        private bool isIRQPending;

        // Extended attributes: the ExRAM byte for the tile being fetched; and the split's tile and line.
        private byte extendedAttribute;
        private bool isSplitTile;
        private int splitTileY;
        private byte splitTileIndex;

        // Multiplier.
        private int multiplicand = 0xFF;
        private int multiplier = 0xFF;

        public MMC5(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.MMC5)
            : base(cartridge, id)
        {
            // Old headers don't give the PRG-RAM size; MMC5 boards have up to 64KB, so give them that much.
            if (cartridge.ProgramRAMSize == 0x2000)
            {
                var ram = new byte[0x10000];
                Array.Copy(cartridge.SRAM, ram, cartridge.SRAM.Length);
                cartridge.SRAM = ram;
                cartridge.ProgramRAMSize = ram.Length;
                this.programRAM = ram;
            }

            this.hasProgramRAM = cartridge.ProgramRAMSize > 0;
            this.UpdateProgramBanks();
            this.UpdateCharacterBanks();
        }

        public override bool UsesExpansionArea => true;

        public override bool WatchesCPUCycles => true;

        public override bool WatchesPPURegisterWrites => true;

        public override IExpansionAudio? ExpansionAudio => this.audio;

        public override void OnCPUCycle()
        {
            // No PPU reads for 3 CPU cycles: rendering stopped (vertical blank, or rendering turned off).
            if (this.isInFrame && ++this.cyclesSincePPURead >= 3)
            {
                this.LeaveFrame();
            }

            this.audio.Clock();
            this.UpdateIRQLine();
        }

        public override void OnPPURegisterWrite(int register, byte value)
        {
            if (register == 0)
            {
                this.isLargeSprites = (value & 0x20) != 0;
            }
            else if (register == 1)
            {
                this.isRenderingEnabled = (value & 0x18) != 0;
            }
        }

        private void LeaveFrame()
        {
            this.isInFrame = false;
            this.lastPPUReadAddress = -1;
            this.sameReadCount = 0;
        }

        private void UpdateIRQLine() => this.IRQLine = (this.isIRQPending && this.isIRQEnabled) || this.audio.IRQLine;

        public override bool WatchesPPUAddressLatch => true;

        /// <summary>
        /// Watches PPU memory accesses by the address they latch (the read itself may happen with other high bits, as the
        /// dummy fetch on dot 340 does).
        /// </summary>
        public override void OnPPUAddressLatched(int address)
        {
            if (address >= 0x3000)
            {
                return;
            }

            this.cyclesSincePPURead = 0;

            if (address >= 0x2000 && address == this.lastPPUReadAddress)
            {
                this.sameReadCount++;
                if (this.sameReadCount == 2)
                {
                    this.OnScanlineDetected();
                }
            }
            else
            {
                this.sameReadCount = 0;
            }

            this.lastPPUReadAddress = address;
        }

        private void OnScanlineDetected()
        {
            if (!this.isInFrame)
            {
                this.isInFrame = true;
                this.scanlineCounter = 0;
                this.isIRQPending = false;
            }
            else
            {
                this.scanlineCounter = (this.scanlineCounter + 1) & 0xFF;
                if (this.scanlineCounter == this.irqScanline)
                {
                    this.isIRQPending = true;
                }
            }

            this.UpdateIRQLine();
        }

        // ---- CPU side ----

        protected override byte ReadProgram(int address)
        {
            // The CPU fetching the NMI vector ends the frame.
            if (address == 0xFFFA || address == 0xFFFB)
            {
                this.LeaveFrame();
            }

            var value = this.ReadWindow(((address - 0x6000) >> 13), address);
            if (address < 0xC000)
            {
                this.audio.OnProgramRead(value);
            }

            return value;
        }

        private byte ReadWindow(int window, int address)
        {
            var offset = this.windowOffsets[window] + (address & 0x1FFF);
            if (this.isWindowRAM[window])
            {
                return this.hasProgramRAM ? this.programRAM[offset % this.programRAM.Length] : this.ReadOpenBus();
            }

            return this.programROM[offset];
        }

        private void WriteWindow(int window, int address, byte value)
        {
            if (this.isWindowRAM[window] && this.hasProgramRAM && this.programRAMProtect1 == 0x02 && this.programRAMProtect2 == 0x01)
            {
                this.programRAM[(this.windowOffsets[window] + (address & 0x1FFF)) % this.programRAM.Length] = value;
            }
        }

        protected override void WriteRegister(int address, byte value) => this.WriteWindow((address - 0x6000) >> 13, address, value);

        protected override byte ReadLow(int address)
        {
            if (address >= 0x6000)
            {
                return this.ReadWindow(0, address);
            }

            if (address >= 0x5C00)
            {
                return this.exRAMMode >= 2 ? this.exRAM[address - 0x5C00] : this.ReadOpenBus();
            }

            switch (address)
            {
                case 0x5010:
                case 0x5015:
                    var audioValue = this.audio.Read(address);
                    this.UpdateIRQLine();
                    return audioValue;
                case 0x5204:
                    var status = (byte)((this.isIRQPending ? 0x80 : 0x00) | (this.isInFrame ? 0x40 : 0x00));
                    this.isIRQPending = false;
                    this.UpdateIRQLine();
                    return status;
                case 0x5205:
                    return (byte)(this.multiplicand * this.multiplier);
                case 0x5206:
                    return (byte)((this.multiplicand * this.multiplier) >> 8);
                default:
                    return this.ReadOpenBus();
            }
        }

        protected override void WriteLow(int address, byte value)
        {
            if (address >= 0x6000)
            {
                this.WriteWindow(0, address, value);
                return;
            }

            if (address >= 0x5C00)
            {
                if (this.exRAMMode <= 1)
                {
                    // In the nametable modes ExRAM is the PPU's; the CPU can only write it while rendering.
                    this.exRAM[address - 0x5C00] = this.isInFrame ? value : (byte)0;
                }
                else if (this.exRAMMode == 2)
                {
                    this.exRAM[address - 0x5C00] = value;
                }

                return;
            }

            if (address >= 0x5000 && address <= 0x5015)
            {
                this.audio.Write(address, value);
                this.UpdateIRQLine();
                return;
            }

            switch (address)
            {
                case 0x5100:
                    this.programMode = value & 0x03;
                    this.UpdateProgramBanks();
                    break;
                case 0x5101:
                    this.characterMode = value & 0x03;
                    this.UpdateCharacterBanks();
                    break;
                case 0x5102:
                    this.programRAMProtect1 = value & 0x03;
                    break;
                case 0x5103:
                    this.programRAMProtect2 = value & 0x03;
                    break;
                case 0x5104:
                    this.exRAMMode = value & 0x03;
                    break;
                case 0x5105:
                    this.nametableMapping = value;
                    break;
                case 0x5106:
                    this.fillTile = value;
                    break;
                case 0x5107:
                    this.fillAttribute = (byte)((value & 0x03) * 0x55);
                    break;
                case 0x5113:
                case 0x5114:
                case 0x5115:
                case 0x5116:
                case 0x5117:
                    this.programRegisters[address - 0x5113] = value;
                    this.UpdateProgramBanks();
                    break;
                case 0x5130:
                    this.characterUpperBits = value & 0x03;
                    break;
                case 0x5200:
                    this.splitControl = value;
                    break;
                case 0x5201:
                    this.splitScroll = value;
                    break;
                case 0x5202:
                    this.splitBank = value;
                    break;
                case 0x5203:
                    this.irqScanline = value;
                    break;
                case 0x5204:
                    this.isIRQEnabled = (value & 0x80) != 0;
                    this.UpdateIRQLine();
                    break;
                case 0x5205:
                    this.multiplicand = value;
                    break;
                case 0x5206:
                    this.multiplier = value;
                    break;
                default:
                    if (address >= 0x5120 && address <= 0x512B)
                    {
                        this.characterRegisters[address - 0x5120] = value | (this.characterUpperBits << 8);
                        this.wasBSetWrittenLast = address >= 0x5128;
                        this.UpdateCharacterBanks();
                    }

                    break;
            }
        }

        private void UpdateProgramBanks()
        {
            // $6000: always RAM, $5113.
            this.SetWindow(0, this.programRegisters[0] & 0x7F, isRAM: true);

            var r = this.programRegisters;
            switch (this.programMode)
            {
                case 0:
                    for (int i = 0; i < 4; i++)
                    {
                        this.SetWindow(1 + i, (r[4] & 0x7C) + i, isRAM: false);
                    }

                    break;
                case 1:
                    this.SetWindow16K(1, r[2]);
                    this.SetWindow(3, (r[4] & 0x7E), isRAM: false);
                    this.SetWindow(4, (r[4] & 0x7E) + 1, isRAM: false);
                    break;
                case 2:
                    this.SetWindow16K(1, r[2]);
                    this.SetWindow(3, r[3] & 0x7F, isRAM: (r[3] & 0x80) == 0);
                    this.SetWindow(4, r[4] & 0x7F, isRAM: false);
                    break;
                default:
                    this.SetWindow(1, r[1] & 0x7F, isRAM: (r[1] & 0x80) == 0);
                    this.SetWindow(2, r[2] & 0x7F, isRAM: (r[2] & 0x80) == 0);
                    this.SetWindow(3, r[3] & 0x7F, isRAM: (r[3] & 0x80) == 0);
                    this.SetWindow(4, r[4] & 0x7F, isRAM: false);
                    break;
            }
        }

        /// <summary>
        /// Points the 16KB pair of windows starting at <paramref name="window"/> at a bank register (bit 7: ROM).
        /// </summary>
        private void SetWindow16K(int window, int register)
        {
            var isRAM = (register & 0x80) == 0;
            var bank = register & 0x7E;
            this.SetWindow(window, bank, isRAM);
            this.SetWindow(window + 1, bank + 1, isRAM);
        }

        private void SetWindow(int window, int bank, bool isRAM)
        {
            this.isWindowRAM[window] = isRAM;
            this.windowOffsets[window] = isRAM
                ? (bank & 0x07) * ProgramBankSize
                : WrapBank(bank, this.programBankCount) * ProgramBankSize;
        }

        private void UpdateCharacterBanks()
        {
            var r = this.characterRegisters;
            for (int slot = 0; slot < 8; slot++)
            {
                // A set: $5120-$5127.
                this.characterOffsetsA[slot] = this.characterMode switch
                {
                    0 => this.CharacterOffset(r[7], 8, slot),
                    1 => this.CharacterOffset(r[slot < 4 ? 3 : 7], 4, slot & 3),
                    2 => this.CharacterOffset(r[((slot >> 1) * 2) + 1], 2, slot & 1),
                    _ => this.CharacterOffset(r[slot], 1, 0),
                };

                // B set: $5128-$512B, the same for both pattern tables.
                var low = slot & 3;
                this.characterOffsetsB[slot] = this.characterMode switch
                {
                    0 => this.CharacterOffset(r[11], 8, low),
                    1 => this.CharacterOffset(r[11], 4, low),
                    2 => this.CharacterOffset(r[low < 2 ? 9 : 11], 2, low & 1),
                    _ => this.CharacterOffset(r[8 + low], 1, 0),
                };
            }
        }

        /// <summary>
        /// The CHR offset of 1KB slot <paramref name="index"/> within a bank of <paramref name="size"/>KB.
        /// </summary>
        private int CharacterOffset(int bank, int size, int index)
            => WrapBank((bank * size) + index, this.characterBankCount) * CharacterBankSize;

        // ---- PPU side ----

        /// <summary>
        /// Gets which of the 8 dots of a tile fetch the PPU is on, as 0 = nametable, 1 = attribute, 2/3 = pattern low/high.
        /// </summary>
        private int FetchStep => (((this.PPUCycle?.Invoke() ?? 1) - 1) & 0x07) >> 1;

        private bool IsSpriteFetch
        {
            get
            {
                var cycle = this.PPUCycle?.Invoke() ?? 0;
                return cycle >= 257 && cycle <= 320;
            }
        }

        private bool IsBackgroundFetch => this.isInFrame && this.isRenderingEnabled && !this.IsSpriteFetch;

        protected override byte ReadCharacter(int address)
        {
            if (this.IsBackgroundFetch)
            {
                if (this.isSplitTile)
                {
                    var bank = WrapBank(this.splitBank, Math.Max(1, this.characterMemory.Length / 0x1000));
                    return this.characterMemory[(bank * 0x1000) + (this.splitTileIndex * 16) + (address & 0x08) + (this.splitTileY & 0x07)];
                }

                if (this.exRAMMode == 1)
                {
                    var bank = (this.extendedAttribute & 0x3F) | (this.characterUpperBits << 6);
                    var offset = (WrapBank(bank, Math.Max(1, this.characterMemory.Length / 0x1000)) * 0x1000) + (address & 0x0FFF);
                    return this.characterMemory[offset];
                }
            }

            return this.characterMemory[this.CharacterOffsetFor(address) + (address & 0x03FF)];
        }

        protected override void WriteCharacter(int address, byte value)
        {
            if (this.isCharacterRAM)
            {
                this.characterMemory[this.CharacterOffsetFor(address) + (address & 0x03FF)] = value;
            }
        }

        private int CharacterOffsetFor(int address)
        {
            var slot = address >> 10;
            bool useB;
            if (!this.isLargeSprites)
            {
                useB = false;
            }
            else if (this.isInFrame && this.isRenderingEnabled)
            {
                useB = !this.IsSpriteFetch;
            }
            else
            {
                useB = this.wasBSetWrittenLast;
            }

            return useB ? this.characterOffsetsB[slot] : this.characterOffsetsA[slot];
        }

        protected override byte ReadNametable(int address)
        {
            var isBackground = this.IsBackgroundFetch;
            var step = isBackground ? this.FetchStep : -1;

            if (isBackground && step == 0)
            {
                this.UpdateSplit();
            }

            if (this.isSplitTile && isBackground)
            {
                return step == 0 ? this.ReadSplitNametable() : this.ReadSplitAttribute();
            }

            if (isBackground && this.exRAMMode == 1)
            {
                if (step == 0)
                {
                    this.extendedAttribute = this.exRAM[address & 0x03FF];
                }
                else if (step == 1)
                {
                    return (byte)(((this.extendedAttribute >> 6) & 0x03) * 0x55);
                }
            }

            var isAttribute = (address & 0x03FF) >= 0x03C0;
            switch ((this.nametableMapping >> (((address >> 10) & 0x03) * 2)) & 0x03)
            {
                case 0:
                    return this.nametableRAM[address & 0x03FF];
                case 1:
                    return this.nametableRAM[0x400 + (address & 0x03FF)];
                case 2:
                    return this.exRAMMode <= 1 ? this.exRAM[address & 0x03FF] : (byte)0;
                default:
                    return isAttribute ? this.fillAttribute : this.fillTile;
            }
        }

        protected override void WriteNametable(int address, byte value)
        {
            switch ((this.nametableMapping >> (((address >> 10) & 0x03) * 2)) & 0x03)
            {
                case 0:
                    this.nametableRAM[address & 0x03FF] = value;
                    break;
                case 1:
                    this.nametableRAM[0x400 + (address & 0x03FF)] = value;
                    break;
                case 2:
                    if (this.exRAMMode <= 1)
                    {
                        this.exRAM[address & 0x03FF] = value;
                    }

                    break;
            }
        }

        /// <summary>
        /// At a tile's nametable fetch, works out whether the tile is in the split region and, if so, which split tile it is.
        /// </summary>
        private void UpdateSplit()
        {
            this.isSplitTile = false;
            if ((this.splitControl & 0x80) == 0 || this.exRAMMode >= 2)
            {
                return;
            }

            // Fetches at dots 321-336 are the first two tiles of the next line; dots 1-256 fetch tiles 2-33.
            var cycle = this.PPUCycle?.Invoke() ?? 0;
            var scanline = this.PPUScanline?.Invoke() ?? 0;
            int column;
            if (cycle >= 321)
            {
                column = (cycle - 321) >> 3;
                scanline++;
            }
            else
            {
                column = ((cycle - 1) >> 3) + 2;
            }

            var threshold = this.splitControl & 0x1F;
            var isRightSide = (this.splitControl & 0x40) != 0;
            this.isSplitTile = isRightSide ? column >= threshold : column < threshold;
            if (!this.isSplitTile)
            {
                return;
            }

            var y = this.splitScroll + scanline;
            if (y >= 240)
            {
                y -= 240;
            }

            this.splitTileY = y;
            this.splitColumn = column & 0x1F;
        }

        private int splitColumn;

        private byte ReadSplitNametable()
        {
            this.splitTileIndex = this.exRAM[((this.splitTileY >> 3) * 32) + this.splitColumn];
            return this.splitTileIndex;
        }

        private byte ReadSplitAttribute()
        {
            var attribute = this.exRAM[0x3C0 + ((this.splitTileY >> 5) * 8) + (this.splitColumn >> 2)];
            var shift = (((this.splitTileY >> 4) & 0x01) * 4) + (((this.splitColumn >> 1) & 0x01) * 2);
            return (byte)(((attribute >> shift) & 0x03) * 0x55);
        }
    }

    /// <summary>
    /// The MMC5's sound (https://www.nesdev.org/wiki/MMC5_audio): two pulse channels like the APU's but without sweep, and
    /// an 8-bit PCM channel. Their envelopes and length counters are clocked at a fixed 240 Hz.
    /// - $5000-$5003 / $5004-$5007: pulse 1 / pulse 2 (duty and envelope, unused, timer low, length and timer high).
    /// - $5010: bit 0 PCM read mode (samples come from CPU reads of $8000-$BFFF), bit 7 PCM IRQ enable. Reading it gives
    ///   bit 7 = PCM IRQ (a read-mode sample of 0), and acknowledges it.
    /// - $5011: PCM sample in write mode ($00 is ignored).
    /// - $5015: bits 0-1 enable the pulses; reading gives their length counter status.
    /// </summary>
    public sealed partial class MMC5Audio : IExpansionAudio
    {
        private const int CyclesPer240Hz = 7457;

        /// <summary>
        /// One PCM step relative to the APU mix (full scale is about as loud as the DMC at full scale).
        /// </summary>
        private const float PCMScale = 0.0022f;

        private static readonly byte[] LengthTable =
        {
            10, 254, 20, 2, 40, 4, 80, 6, 160, 8, 60, 10, 14, 12, 26, 14,
            12, 16, 24, 18, 48, 20, 96, 22, 192, 24, 72, 26, 16, 28, 32, 30,
        };

        private static readonly byte[][] DutyTable =
        {
            new byte[] { 0, 1, 0, 0, 0, 0, 0, 0 },
            new byte[] { 0, 1, 1, 0, 0, 0, 0, 0 },
            new byte[] { 0, 1, 1, 1, 1, 0, 0, 0 },
            new byte[] { 1, 0, 0, 1, 1, 1, 1, 1 },
        };

        // The APU's pulse mix: the two MMC5 pulses are as loud as the APU's.
        private static readonly float[] PulseMix = BuildPulseMix();

        private static float[] BuildPulseMix()
        {
            var table = new float[31];
            for (int i = 1; i < table.Length; i++)
            {
                table[i] = 95.52f / ((8128f / i) + 100f);
            }

            return table;
        }

        private sealed partial class Pulse
        {
            public bool IsEnabled;
            public int LengthCounter;
            private bool isLengthHalted;
            private bool isConstantVolume;
            private int volume;
            private int duty;
            private int period;
            private int timer;
            private int sequence;
            private bool isEnvelopeStarted;
            private int envelopeDivider;
            private int envelopeDecay;

            public void Write(int register, byte value)
            {
                switch (register)
                {
                    case 0:
                        this.duty = value >> 6;
                        this.isLengthHalted = (value & 0x20) != 0;
                        this.isConstantVolume = (value & 0x10) != 0;
                        this.volume = value & 0x0F;
                        break;
                    case 2:
                        this.period = (this.period & 0x700) | value;
                        break;
                    case 3:
                        this.period = (this.period & 0x0FF) | ((value & 0x07) << 8);
                        if (this.IsEnabled)
                        {
                            this.LengthCounter = LengthTable[value >> 3];
                        }

                        this.sequence = 0;
                        this.isEnvelopeStarted = true;
                        break;
                }
            }

            public void ClockTimer()
            {
                if (this.timer == 0)
                {
                    this.timer = this.period;
                    this.sequence = (this.sequence + 1) & 0x07;
                }
                else
                {
                    this.timer--;
                }
            }

            public void ClockEnvelopeAndLength()
            {
                if (this.isEnvelopeStarted)
                {
                    this.isEnvelopeStarted = false;
                    this.envelopeDecay = 15;
                    this.envelopeDivider = this.volume;
                }
                else if (this.envelopeDivider == 0)
                {
                    this.envelopeDivider = this.volume;
                    if (this.envelopeDecay > 0)
                    {
                        this.envelopeDecay--;
                    }
                    else if (this.isLengthHalted)
                    {
                        this.envelopeDecay = 15;
                    }
                }
                else
                {
                    this.envelopeDivider--;
                }

                if (!this.isLengthHalted && this.LengthCounter > 0)
                {
                    this.LengthCounter--;
                }
            }

            public int Output
                => this.LengthCounter == 0 || DutyTable[this.duty][this.sequence] == 0 ? 0
                : this.isConstantVolume ? this.volume : this.envelopeDecay;
        }

        private readonly Pulse pulse1 = new Pulse();
        private readonly Pulse pulse2 = new Pulse();
        private bool isOddCycle;
        private int frameCounter;

        private bool isPCMReadMode;
        private bool isPCMIRQEnabled;
        private bool isPCMIRQPending;
        private byte pcm;

        public bool IRQLine => this.isPCMIRQPending && this.isPCMIRQEnabled;

        public float Output => PulseMix[this.pulse1.Output + this.pulse2.Output] + (this.pcm * PCMScale);

        public void Clock()
        {
            // Pulse timers run every other CPU cycle, as the APU's do.
            this.isOddCycle = !this.isOddCycle;
            if (this.isOddCycle)
            {
                this.pulse1.ClockTimer();
                this.pulse2.ClockTimer();
            }

            if (++this.frameCounter >= CyclesPer240Hz)
            {
                this.frameCounter = 0;
                this.pulse1.ClockEnvelopeAndLength();
                this.pulse2.ClockEnvelopeAndLength();
            }
        }

        public void Write(int address, byte value)
        {
            switch (address)
            {
                case >= 0x5000 and <= 0x5003:
                    this.pulse1.Write(address - 0x5000, value);
                    break;
                case >= 0x5004 and <= 0x5007:
                    this.pulse2.Write(address - 0x5004, value);
                    break;
                case 0x5010:
                    this.isPCMReadMode = (value & 0x01) != 0;
                    this.isPCMIRQEnabled = (value & 0x80) != 0;
                    break;
                case 0x5011:
                    if (!this.isPCMReadMode && value != 0)
                    {
                        this.pcm = value;
                    }

                    break;
                case 0x5015:
                    this.pulse1.IsEnabled = (value & 0x01) != 0;
                    this.pulse2.IsEnabled = (value & 0x02) != 0;
                    if (!this.pulse1.IsEnabled)
                    {
                        this.pulse1.LengthCounter = 0;
                    }

                    if (!this.pulse2.IsEnabled)
                    {
                        this.pulse2.LengthCounter = 0;
                    }

                    break;
            }
        }

        public byte Read(int address)
        {
            if (address == 0x5010)
            {
                var value = (byte)((this.isPCMIRQPending && this.isPCMIRQEnabled ? 0x80 : 0x00) | (this.isPCMReadMode ? 0x01 : 0x00));
                this.isPCMIRQPending = false;
                return value;
            }

            return (byte)((this.pulse1.LengthCounter > 0 ? 0x01 : 0x00) | (this.pulse2.LengthCounter > 0 ? 0x02 : 0x00));
        }

        /// <summary>
        /// A CPU read of $8000-$BFFF: in PCM read mode the value read becomes the sample, and $00 raises the PCM IRQ.
        /// </summary>
        public void OnProgramRead(byte value)
        {
            if (!this.isPCMReadMode)
            {
                return;
            }

            if (value == 0)
            {
                this.isPCMIRQPending = true;
            }
            else
            {
                this.pcm = value;
            }
        }
    }
}
