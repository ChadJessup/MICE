using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/VRC6
    // Konami VRC6 (Akumajou Densetsu, Madara, Esper Dream 2), with two pulse channels and a sawtooth of its own.
    // Registers are a base address plus a 2-bit offset from A0 and A1; mapper 26 (VRC6b) has the two lines swapped.
    // - $8000-$8003: 16KB PRG bank at $8000. $C000-$C003: 8KB PRG bank at $C000. $E000 is fixed to the last bank.
    // - $9000-$9002, $A000-$A002, $B000-$B002: pulse 1, pulse 2 and sawtooth (see VRC6Audio); $9003: audio frequency control.
    // - $B003: PPU banking. Bits 0-1 CHR layout, bits 2-3 mirroring (0 = vertical, 1 = horizontal, 2 = one-screen A,
    //   3 = one-screen B), bit 7 PRG-RAM enable.
    // - $D000-$D003, $E000-$E003: CHR registers R0-R7.
    // - $F000: IRQ latch, $F001: IRQ control, $F002: IRQ acknowledge.
    // CHR layouts: 0 = eight 1KB banks R0-R7; 1 = four 2KB banks R0-R3; 2 and 3 = 1KB banks R0-R3 at $0000-$0FFF and
    // 2KB banks R4, R5 at $1000-$1FFF.
    [Mapper(MemoryMapperIds.VRC6)]
    [Mapper(MemoryMapperIds.VRC6b)]
    public partial class VRC6 : BankedMapper
    {
        private readonly bool isVRC6b;
        private readonly VRCIRQ irq = new VRCIRQ();
        private readonly VRC6Audio audio = new VRC6Audio();
        private readonly int[] characterRegisters = new int[8];
        private int bankingMode;

        public VRC6(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.VRC6)
            : base(cartridge, id)
        {
            this.isVRC6b = id == MemoryMapperIds.VRC6b;
            this.isProgramRAMEnabled = false;
            this.SelectProgram16K(0, 0);
            this.SelectProgram8K(2, -2);
            this.SelectProgram8K(3, -1);
            this.UpdateCharacterBanks();
        }

        public override bool WatchesCPUCycles => true;

        public override IExpansionAudio? ExpansionAudio => this.audio;

        public override void OnCPUCycle()
        {
            this.irq.Clock();
            this.IRQLine = this.irq.IRQLine;
            this.audio.Clock();
        }

        protected override void WriteRegister(int address, byte value)
        {
            var offset = address & 0x03;
            if (this.isVRC6b)
            {
                offset = ((offset & 0x01) << 1) | ((offset & 0x02) >> 1);
            }

            switch (address & 0xF000)
            {
                case 0x8000:
                    this.SelectProgram16K(0, value & 0x0F);
                    break;
                case 0x9000:
                case 0xA000:
                    this.audio.Write(address & 0xF000, offset, value);
                    break;
                case 0xB000:
                    if (offset == 3)
                    {
                        this.bankingMode = value;
                        this.isProgramRAMEnabled = (value & 0x80) != 0;
                        this.UpdateCharacterBanks();
                        this.SetMirroring(((value >> 2) & 0x03) switch
                        {
                            0 => NametableMirroring.Vertical,
                            1 => NametableMirroring.Horizontal,
                            2 => NametableMirroring.ScreenA,
                            _ => NametableMirroring.ScreenB,
                        });

                        // TODO(port): bit 4 (nametables from CHR-ROM) and the CHR A10 rules of $B003 bit 5 aren't
                        // emulated; no released VRC6 game sets them.
                    }
                    else
                    {
                        this.audio.Write(0xB000, offset, value);
                    }

                    break;
                case 0xC000:
                    this.SelectProgram8K(2, value & 0x1F);
                    break;
                case 0xD000:
                case 0xE000:
                    this.characterRegisters[(((address >> 12) - 0x0D) * 4) + offset] = value;
                    this.UpdateCharacterBanks();
                    break;
                case 0xF000:
                    switch (offset)
                    {
                        case 0: this.irq.WriteLatch(value); break;
                        case 1: this.irq.WriteControl(value); break;
                        case 2: this.irq.Acknowledge(); break;
                    }

                    this.IRQLine = this.irq.IRQLine;
                    break;
            }
        }

        private void UpdateCharacterBanks()
        {
            var r = this.characterRegisters;
            switch (this.bankingMode & 0x03)
            {
                case 0:
                    for (int i = 0; i < 8; i++)
                    {
                        this.SelectCharacter1K(i, r[i]);
                    }

                    break;
                case 1:
                    for (int i = 0; i < 4; i++)
                    {
                        this.SelectCharacter2K(i, r[i]);
                    }

                    break;
                default:
                    for (int i = 0; i < 4; i++)
                    {
                        this.SelectCharacter1K(i, r[i]);
                    }

                    this.SelectCharacter2K(2, r[4]);
                    this.SelectCharacter2K(3, r[5]);
                    break;
            }
        }
    }

    /// <summary>
    /// The VRC6's sound: two pulse channels with 8 duty settings and a sawtooth, all clocked at the CPU rate.
    /// </summary>
    public sealed partial class VRC6Audio : IExpansionAudio
    {
        /// <summary>
        /// One step of output (pulse volume 0-15, sawtooth 0-31) relative to the APU mix: a full-volume VRC6 pulse is about
        /// as loud as a full-volume APU square.
        /// </summary>
        private const float OutputScale = 0.0099f;

        private sealed partial class Pulse
        {
            public int Volume;
            public int Duty;
            public bool IsConstant;
            public int Period;
            public bool IsEnabled;
            private int timer;
            private int step;

            public void Write(int offset, byte value)
            {
                switch (offset)
                {
                    case 0:
                        this.Volume = value & 0x0F;
                        this.Duty = (value >> 4) & 0x07;
                        this.IsConstant = (value & 0x80) != 0;
                        break;
                    case 1:
                        this.Period = (this.Period & 0xF00) | value;
                        break;
                    case 2:
                        this.Period = (this.Period & 0x0FF) | ((value & 0x0F) << 8);
                        this.IsEnabled = (value & 0x80) != 0;
                        if (!this.IsEnabled)
                        {
                            this.step = 15;
                        }

                        break;
                }
            }

            public void Clock(int shift)
            {
                if (!this.IsEnabled)
                {
                    return;
                }

                if (--this.timer <= 0)
                {
                    this.timer = (this.Period >> shift) + 1;
                    this.step = (this.step - 1) & 0x0F;
                }
            }

            public int Output => !this.IsEnabled ? 0 : this.IsConstant || this.step <= this.Duty ? this.Volume : 0;
        }

        private readonly Pulse pulse1 = new Pulse();
        private readonly Pulse pulse2 = new Pulse();

        private int sawRate;
        private int sawPeriod;
        private bool isSawEnabled;
        private int sawTimer;
        private int sawStep;
        private int sawAccumulator;

        private bool isHalted;
        private int frequencyShift;

        public float Output => (this.pulse1.Output + this.pulse2.Output + (this.sawAccumulator >> 3)) * OutputScale;

        /// <param name="baseAddress">$9000 (pulse 1), $A000 (pulse 2) or $B000 (sawtooth).</param>
        public void Write(int baseAddress, int offset, byte value)
        {
            if (baseAddress == 0x9000 && offset == 3)
            {
                this.isHalted = (value & 0x01) != 0;
                this.frequencyShift = (value & 0x04) != 0 ? 8 : (value & 0x02) != 0 ? 4 : 0;
                return;
            }

            switch (baseAddress)
            {
                case 0x9000:
                    this.pulse1.Write(offset, value);
                    break;
                case 0xA000:
                    this.pulse2.Write(offset, value);
                    break;
                default:
                    switch (offset)
                    {
                        case 0:
                            this.sawRate = value & 0x3F;
                            break;
                        case 1:
                            this.sawPeriod = (this.sawPeriod & 0xF00) | value;
                            break;
                        case 2:
                            this.sawPeriod = (this.sawPeriod & 0x0FF) | ((value & 0x0F) << 8);
                            this.isSawEnabled = (value & 0x80) != 0;
                            if (!this.isSawEnabled)
                            {
                                this.sawAccumulator = 0;
                                this.sawStep = 0;
                            }

                            break;
                    }

                    break;
            }
        }

        public void Clock()
        {
            if (this.isHalted)
            {
                return;
            }

            this.pulse1.Clock(this.frequencyShift);
            this.pulse2.Clock(this.frequencyShift);

            if (!this.isSawEnabled)
            {
                return;
            }

            if (--this.sawTimer <= 0)
            {
                this.sawTimer = (this.sawPeriod >> this.frequencyShift) + 1;

                // The accumulator adds the rate on every second step, and clears after the 14th.
                this.sawStep++;
                if (this.sawStep == 14)
                {
                    this.sawStep = 0;
                    this.sawAccumulator = 0;
                }
                else if ((this.sawStep & 1) == 0)
                {
                    this.sawAccumulator = (this.sawAccumulator + this.sawRate) & 0xFF;
                }
            }
        }
    }
}
