using MICE.Common.Helpers;
using MICE.Common.Interfaces;
using MICE.Components.CPU;
using MICE.Nintendo.Loaders;
using System;
using System.Linq;
using System.Runtime.CompilerServices;

namespace MICE.Nintendo.Mappers
{
    // https://wiki.nesdev.com/w/index.php/MMC1
    [Mapper(MemoryMapperIds.MMC1)]
    public class MMC1 : BaseMapper
    {
        private const int CharacterBankSize4kb = 0x1000;

        // The console's 2KB of nametable RAM, arranged by the mirroring mode MMC1 selects at runtime.
        private readonly byte[] nametableRAM = new byte[0x800];

        // All CHR banks back to back, addressed in 4KB pieces.
        private readonly byte[] characterMemory;
        private readonly bool isCharacterRAM;

        // PRG bank at $8000-$BFFF.
        private byte[] currentProgramROMBank8000;

        // PRG bank at $C000-$FFFF.
        private byte[] currentProgramROMBankC000;

        // Offsets into characterMemory for PPU $0000-$0FFF and $1000-$1FFF.
        private int currentCharacterROMBank0000;
        private int currentCharacterROMBank1000;

        private byte characterBank0;
        private byte characterBank1;
        private byte programBank;

        /// <summary>
        /// Control ($8000-$9FFF)
        /// </summary>
        public byte Control { get; private set; }

        protected ProgramROMBankMode ProgramRomBankMode { get; private set; }
        protected CharacterROMBankMode CharacterRomBankMode { get; private set; }
        protected NametableMirroring Mirroring { get; private set; }

        public MMC1(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.MMC1)
            : base(id.ToString(), cartridge)
        {
            if (!this.cartridge.CharacterRomBanks.Any())
            {
                this.cartridge.CharacterRomBanks.Add(new byte[0x2000]);
                this.isCharacterRAM = true;
            }

            this.characterMemory = this.cartridge.CharacterRomBanks.SelectMany(bank => bank).ToArray();

            // Power-on state: PRG mode 3 (switchable bank at $8000, last bank fixed at $C000).
            this.ParseControlRegister(0x0C);
            this.Mirroring = this.cartridge.MirroringMode == MirroringMode.Vertical
                ? NametableMirroring.Vertical
                : NametableMirroring.Horizontal;

            this.UpdateBanks();
        }

        /// <summary>
        /// Load register ($8000-$FFFF)
        /// </summary>
        public ShiftRegister8Bit LoadRegister { get; } = new ShiftRegister8Bit("Load Register");

        public override void AddMemorySegment(IMemorySegment memorySegment)
        {
            // All banks, SRAM and nametable RAM are handled inside the mapper.
        }

        /// <summary>
        /// Reads a ushort from a Cartridge's addressable memory space.
        /// </summary>
        /// <param name="index">The index to read from.</param>
        /// <returns>The data that was read.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override ushort ReadShort(int index) => (ushort)(this.ReadByte(index + 1) << 8 | this.ReadByte(index));

        /// <summary>
        /// Reads a byte from a Cartridge's addressable memory space.
        /// </summary>
        /// <param name="index">The index to read from.</param>
        /// <returns>The data that was read.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override byte ReadByte(int address)
        {
            if (address >= 0xC000)
            {
                return this.currentProgramROMBankC000[address - 0xC000];
            }

            if (address >= 0x8000)
            {
                return this.currentProgramROMBank8000[address - 0x8000];
            }

            if (address >= 0x6000)
            {
                return this.cartridge.SRAM[address - 0x6000];
            }

            if (address < 0x1000)
            {
                return this.characterMemory[this.currentCharacterROMBank0000 + address];
            }

            if (address < 0x2000)
            {
                return this.characterMemory[this.currentCharacterROMBank1000 + (address - 0x1000)];
            }

            if (address < 0x3000)
            {
                return this.nametableRAM[this.GetNametableAddress(address)];
            }

            return 0x00;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override void Write(int address, byte value)
        {
            if (address >= 0x8000)
            {
                this.HandleLoadRegister(address, value);
            }
            else if (address >= 0x6000)
            {
                this.cartridge.SRAM[address - 0x6000] = value;
            }
            else if (address < 0x2000)
            {
                this.WriteMemory(address, value);
            }
            else if (address < 0x3000)
            {
                this.nametableRAM[this.GetNametableAddress(address)] = value;
            }
        }

        public override void Write(int index, ushort value) => throw new NotImplementedException();

        public override void CopyBytes(ushort startAddress, Span<byte> destination, int destinationIndex, int length) => throw new NotImplementedException();

        private int loadRegisterWriteCount;
        private long lastWriteCycle = long.MinValue;

        private void HandleLoadRegister(int address, byte value)
        {
            // MMC1 ignores a write on the cycle right after another write, e.g. the second write of a read-modify-write
            // instruction like INC $8000.
            var cycle = this.CPUCycle?.Invoke() ?? long.MinValue;
            var isConsecutive = cycle != long.MinValue && cycle == this.lastWriteCycle + 1;
            this.lastWriteCycle = cycle;

            if (isConsecutive)
            {
                return;
            }

            if (value.GetBit(7))
            {
                this.ResetLoadRegister();
                this.ParseControlRegister((byte)(this.Control | 0x0C));
                this.UpdateBanks();
                return;
            }

            this.LoadRegister.Write(value);
            this.loadRegisterWriteCount++;

            if (this.loadRegisterWriteCount == 5)
            {
                this.ParseLoadRegister(address);
                this.ResetLoadRegister();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int GetNametableAddress(int address)
        {
            var offset = address & 0x03FF;

            switch (this.Mirroring)
            {
                case NametableMirroring.SingleScreenLower:
                    return offset;
                case NametableMirroring.SingleScreenUpper:
                    return 0x400 + offset;
                case NametableMirroring.Vertical:
                    return (address & 0x0400) + offset;
                default:
                    return ((address & 0x0800) >> 1) + offset;
            }
        }

        private void ParseLoadRegister(int address)
        {
            var value = this.LoadRegister.Read();

            switch (address)
            {
                case var _ when address <= 0x9FFF:
                    this.ParseControlRegister(value);
                    break;
                case var _ when address <= 0xBFFF:
                    this.characterBank0 = value;
                    break;
                case var _ when address <= 0xDFFF:
                    this.characterBank1 = value;
                    break;
                default:
                    this.programBank = value;
                    break;
            }

            this.UpdateBanks();
        }

        private void ParseControlRegister(byte loadRegisterValue)
        {
            this.Control = loadRegisterValue;
            this.Mirroring = (NametableMirroring)(this.Control & 0x03);
            this.CharacterRomBankMode = (CharacterROMBankMode)((this.Control >> 4) & 1);
            this.ProgramRomBankMode = (ProgramROMBankMode)((this.Control >> 2) & 3);
        }

        private void UpdateBanks()
        {
            this.SetCharacterRomBanks();
            this.SetProgramRomBanks();
        }

        private void SetCharacterRomBanks()
        {
            var bankCount4kb = this.characterMemory.Length / CharacterBankSize4kb;

            switch (this.CharacterRomBankMode)
            {
                case CharacterROMBankMode.Switch8kb:
                    // Low bit is ignored in 8KB mode.
                    var bank = (this.characterBank0 & 0x1E) % bankCount4kb;
                    this.currentCharacterROMBank0000 = bank * CharacterBankSize4kb;
                    this.currentCharacterROMBank1000 = ((bank + 1) % bankCount4kb) * CharacterBankSize4kb;
                    break;
                case CharacterROMBankMode.SwitchTwo4kb:
                    this.currentCharacterROMBank0000 = ((this.characterBank0 & 0x1F) % bankCount4kb) * CharacterBankSize4kb;
                    this.currentCharacterROMBank1000 = ((this.characterBank1 & 0x1F) % bankCount4kb) * CharacterBankSize4kb;
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected CharacterROMBankMode: {this.CharacterRomBankMode}");
            }
        }

        private void SetProgramRomBanks()
        {
            var banks = this.cartridge.ProgramROMBanks;
            var bank = (this.programBank & 0x0F) % banks.Count;

            // TODO(port): 512KB boards (SUROM) use CHR bank bit 4 to select the PRG-ROM half; not handled.
            switch (this.ProgramRomBankMode)
            {
                case ProgramROMBankMode.Switch32kbAt8000:
                case ProgramROMBankMode.Switch32kbAt8000Dupe:
                    // Low bit is ignored in 32KB mode.
                    var bank32 = bank & 0x0E;
                    this.currentProgramROMBank8000 = banks[bank32 % banks.Count];
                    this.currentProgramROMBankC000 = banks[(bank32 + 1) % banks.Count];
                    break;
                case ProgramROMBankMode.FixedFirstBankSwitchLast:
                    this.currentProgramROMBank8000 = banks[0];
                    this.currentProgramROMBankC000 = banks[bank];
                    break;
                case ProgramROMBankMode.FixLastBankSwitchFirst:
                    this.currentProgramROMBank8000 = banks[bank];
                    this.currentProgramROMBankC000 = banks[banks.Count - 1];
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected ProgramROMBankMode: {this.ProgramRomBankMode}");
            }
        }

        private void ResetLoadRegister()
        {
            this.LoadRegister.WriteInternal(0);
            this.loadRegisterWriteCount = 0;
        }

        private void WriteMemory(int address, byte value)
        {
            // Only CHR-RAM is writable; writes to CHR-ROM are ignored.
            if (!this.isCharacterRAM)
            {
                return;
            }

            if (address < 0x1000)
            {
                this.characterMemory[this.currentCharacterROMBank0000 + address] = value;
            }
            else
            {
                this.characterMemory[this.currentCharacterROMBank1000 + (address - 0x1000)] = value;
            }
        }

        protected enum CharacterROMBankMode
        {
            Switch8kb = 0,
            SwitchTwo4kb = 1
        }

        protected enum ProgramROMBankMode
        {
            Switch32kbAt8000 = 0,
            Switch32kbAt8000Dupe = 1,
            FixedFirstBankSwitchLast = 2,
            FixLastBankSwitchFirst = 3,
        }

        protected enum NametableMirroring
        {
            SingleScreenLower = 0,
            SingleScreenUpper = 1,
            Vertical = 2,
            Horizontal = 3,
        }
    }
}
