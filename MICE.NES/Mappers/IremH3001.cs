using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_065
    // Irem H3001 (Daiku no Gen-san 2, Kaiketsu Yanchamaru 3, Spartan X 2):
    // - $8000, $A000, $C000: 8KB PRG banks at $8000, $A000, $C000. $E000 is fixed to the last bank.
    // - $9001: bit 7 mirroring (0 = vertical, 1 = horizontal).
    // - $9003: bit 7 IRQ enable. $9004: reload the counter from the reload value. $9005/$9006: reload value high/low.
    //   Writes to $9003 and $9004 acknowledge the IRQ.
    // - $B000-$B007: the eight 1KB CHR banks.
    // The 16-bit counter counts down every CPU cycle while enabled; reaching 0 raises an IRQ and stops it.
    [Mapper(MemoryMapperIds.H3001)]
    public partial class IremH3001 : BankedMapper
    {
        private bool isIRQEnabled;
        private int irqCounter;
        private int irqReloadValue;

        public IremH3001(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.H3001)
            : base(cartridge, id)
        {
            this.hasProgramRAM = false;
            this.SelectProgram8K(0, 0);
            this.SelectProgram8K(1, 1);
            this.SelectProgram8K(2, -2);
        }

        public override bool WatchesCPUCycles => true;

        public override void OnCPUCycle()
        {
            if (this.isIRQEnabled && this.irqCounter > 0)
            {
                this.irqCounter--;
                if (this.irqCounter == 0)
                {
                    this.isIRQEnabled = false;
                    this.IRQLine = true;
                }
            }
        }

        protected override void WriteRegister(int address, byte value)
        {
            switch (address)
            {
                case 0x8000:
                    this.SelectProgram8K(0, value);
                    break;
                case 0x9001:
                    this.SetMirroring((value & 0x80) != 0 ? NametableMirroring.Horizontal : NametableMirroring.Vertical);
                    break;
                case 0x9003:
                    this.isIRQEnabled = (value & 0x80) != 0;
                    this.IRQLine = false;
                    break;
                case 0x9004:
                    this.irqCounter = this.irqReloadValue;
                    this.IRQLine = false;
                    break;
                case 0x9005:
                    this.irqReloadValue = (this.irqReloadValue & 0x00FF) | (value << 8);
                    break;
                case 0x9006:
                    this.irqReloadValue = (this.irqReloadValue & 0xFF00) | value;
                    break;
                case 0xA000:
                    this.SelectProgram8K(1, value);
                    break;
                case 0xC000:
                    this.SelectProgram8K(2, value);
                    break;
                default:
                    if (address >= 0xB000 && address <= 0xB007)
                    {
                        this.SelectCharacter1K(address & 0x07, value);
                    }

                    break;
            }
        }
    }
}
