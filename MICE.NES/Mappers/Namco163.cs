using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/Namco_163
    // Namco 129/163 (Splatterhouse: Wanpaku Graffiti, Rolling Thunder, Megami Tensei II, Final Lap), with up to eight
    // wavetable sound channels.
    // - $4800-$4FFF: data port into the chip's 128 bytes of RAM (sound registers and wave samples), at the address set by
    //   $F800; bit 7 of that address makes each access step it.
    // - $5000-$57FF / $5800-$5FFF: IRQ counter low bits / bits 8-14 with bit 7 = enable. Both are readable; writes
    //   acknowledge the IRQ. The 15-bit counter counts up every CPU cycle while enabled, and raises an IRQ at $7FFF.
    // - $8000-$BFFF: 1KB CHR banks 0-7 (one per $800). Values $E0-$FF pick a page of nametable RAM instead, unless
    //   $E800 bit 6 (for $0000-$0FFF) or bit 7 (for $1000-$1FFF) turns that off.
    // - $C000-$DFFF: the four nametables (one per $800). Values $E0-$FF pick nametable RAM page (bit 0), others CHR-ROM.
    // - $E000: bits 0-5 8KB PRG bank at $8000, bit 6 disables sound. $E800: bits 0-5 PRG bank at $A000. $F000: bits 0-5
    //   PRG bank at $C000. $E000 is fixed to the last bank.
    // - $F800: the data port address.
    [Mapper(MemoryMapperIds.Namcot106)]
    public partial class Namco163 : BankedMapper
    {
        private readonly Namco163Audio audio = new Namco163Audio();
        private readonly int[] characterRegisters = new int[8];
        private int characterRAMDisable;

        private int irqCounter;
        private bool isIRQEnabled;

        public Namco163(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.Namcot106)
            : base(cartridge, id)
        {
            this.SelectProgram8K(3, -1);
        }

        public override bool UsesExpansionArea => true;

        public override bool WatchesCPUCycles => true;

        public override IExpansionAudio? ExpansionAudio => this.audio;

        public override void OnCPUCycle()
        {
            if (this.isIRQEnabled && this.irqCounter < 0x7FFF)
            {
                this.irqCounter++;
                if (this.irqCounter == 0x7FFF)
                {
                    this.IRQLine = true;
                }
            }

            this.audio.Clock();
        }

        protected override byte ReadLow(int address)
        {
            switch (address & 0xF800)
            {
                case 0x4800:
                    return this.audio.ReadData();
                case 0x5000:
                    return (byte)this.irqCounter;
                case 0x5800:
                    return (byte)((this.irqCounter >> 8) | (this.isIRQEnabled ? 0x80 : 0x00));
                default:
                    return base.ReadLow(address);
            }
        }

        protected override void WriteLow(int address, byte value)
        {
            switch (address & 0xF800)
            {
                case 0x4800:
                    this.audio.WriteData(value);
                    break;
                case 0x5000:
                    this.irqCounter = (this.irqCounter & 0x7F00) | value;
                    this.IRQLine = false;
                    break;
                case 0x5800:
                    this.irqCounter = (this.irqCounter & 0x00FF) | ((value & 0x7F) << 8);
                    this.isIRQEnabled = (value & 0x80) != 0;
                    this.IRQLine = false;
                    break;
                default:
                    this.WriteProgramRAM(address, value);
                    break;
            }
        }

        protected override void WriteRegister(int address, byte value)
        {
            var register = address & 0xF800;
            if (register < 0xC000)
            {
                var slot = (register - 0x8000) >> 11;
                this.characterRegisters[slot] = value;
                this.UpdateCharacterSlot(slot);
                return;
            }

            if (register < 0xE000)
            {
                var slot = (register - 0xC000) >> 11;
                if (value >= 0xE0)
                {
                    this.SelectNametable(slot, value & 0x01);
                }
                else
                {
                    this.SelectNametableToCharacter(slot, value);
                }

                return;
            }

            switch (register)
            {
                case 0xE000:
                    this.SelectProgram8K(0, value & 0x3F);
                    this.audio.IsDisabled = (value & 0x40) != 0;
                    break;
                case 0xE800:
                    this.SelectProgram8K(1, value & 0x3F);
                    this.characterRAMDisable = value >> 6;
                    for (int slot = 0; slot < 8; slot++)
                    {
                        this.UpdateCharacterSlot(slot);
                    }

                    break;
                case 0xF000:
                    this.SelectProgram8K(2, value & 0x3F);
                    break;
                case 0xF800:
                    this.audio.SetAddress(value);
                    break;
            }
        }

        private void UpdateCharacterSlot(int slot)
        {
            var value = this.characterRegisters[slot];
            var isRAMAllowed = (this.characterRAMDisable & (slot < 4 ? 0x01 : 0x02)) == 0;

            if (value >= 0xE0 && isRAMAllowed)
            {
                this.SelectCharacterToNametableRAM(slot, value & 0x01);
            }
            else
            {
                this.SelectCharacter1K(slot, value);
            }
        }
    }

    /// <summary>
    /// The Namco 163's sound (https://www.nesdev.org/wiki/Namco_163_audio): up to eight channels playing 4-bit wave samples
    /// out of the chip's 128 bytes of RAM. Channel registers sit at the top of the RAM, eight bytes each (channel 7 at $78):
    /// - +0, +2, +4 bits 0-1: 18-bit frequency. +4 bits 2-7: wave length (256 - value, in 4-bit samples).
    /// - +1, +3, +5: 24-bit phase. +6: wave start address (in samples). +7: bits 0-3 volume.
    /// - $7F bits 4-6: number of enabled channels minus 1 (channels 7 down to 8 - N).
    /// The chip updates one channel every 15 CPU cycles, in turn, and outputs each in turn too; that multiplexing is
    /// averaged here, so more channels mean each is quieter, as on hardware.
    /// </summary>
    public sealed partial class Namco163Audio : IExpansionAudio
    {
        /// <summary>
        /// One step of (sample - 8) * volume relative to the APU mix: a lone channel at full volume is about 0.25.
        /// </summary>
        private const float OutputScale = 0.0021f;

        private const int CyclesPerChannelUpdate = 15;

        private readonly byte[] ram = new byte[128];
        private readonly int[] channelOutputs = new int[8];
        private int address;
        private bool isAutoIncrement;
        private int cycleCounter;
        private int currentChannel = 7;

        public bool IsDisabled { get; set; }

        private int EnabledChannels => ((this.ram[0x7F] >> 4) & 0x07) + 1;

        public float Output
        {
            get
            {
                if (this.IsDisabled)
                {
                    return 0;
                }

                var count = this.EnabledChannels;
                var sum = 0;
                for (int channel = 8 - count; channel < 8; channel++)
                {
                    sum += this.channelOutputs[channel];
                }

                return sum * OutputScale / count;
            }
        }

        public void SetAddress(byte value)
        {
            this.address = value & 0x7F;
            this.isAutoIncrement = (value & 0x80) != 0;
        }

        public byte ReadData()
        {
            var value = this.ram[this.address];
            this.StepAddress();
            return value;
        }

        public void WriteData(byte value)
        {
            this.ram[this.address] = value;
            this.StepAddress();
        }

        private void StepAddress()
        {
            if (this.isAutoIncrement)
            {
                this.address = (this.address + 1) & 0x7F;
            }
        }

        public void Clock()
        {
            if (this.IsDisabled || ++this.cycleCounter < CyclesPerChannelUpdate)
            {
                return;
            }

            this.cycleCounter = 0;
            this.UpdateChannel(this.currentChannel);

            this.currentChannel--;
            if (this.currentChannel < 8 - this.EnabledChannels)
            {
                this.currentChannel = 7;
            }
        }

        private void UpdateChannel(int channel)
        {
            var b = 0x40 + (channel * 8);
            var frequency = this.ram[b] | (this.ram[b + 2] << 8) | ((this.ram[b + 4] & 0x03) << 16);
            var phase = this.ram[b + 1] | (this.ram[b + 3] << 8) | (this.ram[b + 5] << 16);
            var length = 256 - (this.ram[b + 4] & 0xFC);
            var waveAddress = this.ram[b + 6];
            var volume = this.ram[b + 7] & 0x0F;

            phase = (phase + frequency) % (length << 16);

            var sampleIndex = ((phase >> 16) + waveAddress) & 0xFF;
            var sampleByte = this.ram[sampleIndex >> 1];
            var sample = (sampleIndex & 1) == 0 ? sampleByte & 0x0F : sampleByte >> 4;
            this.channelOutputs[channel] = (sample - 8) * volume;

            this.ram[b + 1] = (byte)phase;
            this.ram[b + 3] = (byte)(phase >> 8);
            this.ram[b + 5] = (byte)(phase >> 16);
        }
    }
}
