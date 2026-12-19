using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/RAMBO-1
    // Tengen RAMBO-1 (Klax, Shinobi, Skull & Crossbones): an MMC3-like chip with three more bank registers.
    // - $8000 (even): bank select. Bits 0-3 pick the register (R0-R9, RF), bit 5 puts CHR in 1KB mode, bit 6 picks the PRG
    //   layout, bit 7 swaps the CHR halves.
    // - $8001 (odd): bank data.
    // - $A000 (even): mirroring, 0 = vertical, 1 = horizontal.
    // - $C000 (even): IRQ latch. $C001 (odd): bit 0 IRQ mode (0 = scanlines via PPU A12, 1 = every 4 CPU cycles);
    //   the counter reloads on the next clock.
    // - $E000 (even): IRQ disable and acknowledge. $E001 (odd): IRQ enable.
    // CHR: R0/R1 are 2KB banks at $0000/$0800, or in 1KB mode R0, R8, R1, R9 at $0000-$0C00; R2-R5 are 1KB banks at
    // $1000-$1C00. PRG: R6, R7, RF at $8000, $A000, $C000 (layout 1: RF, R6, R7); $E000 is fixed to the last bank.
    // The counter clock and the IRQ delay follow Mesen's RAMBO-1 (which fixes Hard Drivin').
    [Mapper(MemoryMapperIds.RAMBO1)]
    public partial class RAMBO1 : BankedMapper
    {
        private const int A12LowDotsToClock = 10;

        private readonly int[] registers = new int[16];
        private int bankSelect;

        private int irqLatch;
        private int irqCounter;
        private bool isIRQReloadPending;
        private bool isIRQEnabled;
        private bool isCPUCycleMode;
        private int cpuCyclePrescaler;
        private int irqDelay;
        private long a12LowSinceDot = long.MinValue / 2;

        public RAMBO1(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.RAMBO1)
            : base(cartridge, id)
        {
            this.hasProgramRAM = false;
            this.UpdateBanks();
        }

        public override bool WatchesPPUA12 => true;

        public override bool WatchesCPUCycles => true;

        public override void OnCPUCycle()
        {
            if (this.irqDelay > 0 && --this.irqDelay == 0)
            {
                this.IRQLine = true;
            }

            if (this.isCPUCycleMode)
            {
                this.cpuCyclePrescaler = (this.cpuCyclePrescaler + 1) & 0x03;
                if (this.cpuCyclePrescaler == 0)
                {
                    this.ClockIRQCounter(1);
                }
            }
        }

        public override void OnPPUA12Changed(bool isHigh)
        {
            var dot = this.PPUDot?.Invoke() ?? 0;
            if (!isHigh)
            {
                this.a12LowSinceDot = dot;
                return;
            }

            if (!this.isCPUCycleMode && dot - this.a12LowSinceDot > A12LowDotsToClock)
            {
                this.ClockIRQCounter(2);
            }
        }

        private void ClockIRQCounter(int delay)
        {
            if (this.isIRQReloadPending)
            {
                this.irqCounter = this.irqLatch <= 1 ? this.irqLatch + 1 : this.irqLatch + 2;
                this.isIRQReloadPending = false;
            }
            else if (this.irqCounter == 0)
            {
                this.irqCounter = this.irqLatch + 1;
            }

            this.irqCounter--;
            if (this.irqCounter == 0 && this.isIRQEnabled)
            {
                this.irqDelay = delay;
            }
        }

        protected override void WriteRegister(int address, byte value)
        {
            var isOdd = (address & 1) != 0;
            switch (address & 0xE000)
            {
                case 0x8000:
                    if (isOdd)
                    {
                        this.registers[this.bankSelect & 0x0F] = value;
                    }
                    else
                    {
                        this.bankSelect = value;
                    }

                    this.UpdateBanks();
                    break;
                case 0xA000:
                    if (!isOdd)
                    {
                        this.SetMirroring((value & 0x01) != 0 ? NametableMirroring.Horizontal : NametableMirroring.Vertical);
                    }

                    break;
                case 0xC000:
                    if (isOdd)
                    {
                        this.isCPUCycleMode = (value & 0x01) != 0;
                        if (this.isCPUCycleMode)
                        {
                            this.cpuCyclePrescaler = 0;
                        }

                        this.isIRQReloadPending = true;
                    }
                    else
                    {
                        this.irqLatch = value;
                    }

                    break;
                default:
                    if (isOdd)
                    {
                        this.isIRQEnabled = true;
                    }
                    else
                    {
                        this.isIRQEnabled = false;
                        this.irqDelay = 0;
                        this.IRQLine = false;
                    }

                    break;
            }
        }

        private void UpdateBanks()
        {
            var swap = (this.bankSelect & 0x80) != 0 ? 4 : 0;
            if ((this.bankSelect & 0x20) != 0)
            {
                this.SelectCharacter1K(0 ^ swap, this.registers[0]);
                this.SelectCharacter1K(1 ^ swap, this.registers[8]);
                this.SelectCharacter1K(2 ^ swap, this.registers[1]);
                this.SelectCharacter1K(3 ^ swap, this.registers[9]);
            }
            else
            {
                this.SelectCharacter1K(0 ^ swap, this.registers[0] & 0xFE);
                this.SelectCharacter1K(1 ^ swap, this.registers[0] | 0x01);
                this.SelectCharacter1K(2 ^ swap, this.registers[1] & 0xFE);
                this.SelectCharacter1K(3 ^ swap, this.registers[1] | 0x01);
            }

            for (int i = 0; i < 4; i++)
            {
                this.SelectCharacter1K((4 + i) ^ swap, this.registers[2 + i]);
            }

            if ((this.bankSelect & 0x40) != 0)
            {
                this.SelectProgram8K(0, this.registers[15]);
                this.SelectProgram8K(1, this.registers[6]);
                this.SelectProgram8K(2, this.registers[7]);
            }
            else
            {
                this.SelectProgram8K(0, this.registers[6]);
                this.SelectProgram8K(1, this.registers[7]);
                this.SelectProgram8K(2, this.registers[15]);
            }

            this.SelectProgram8K(3, -1);
        }
    }
}
