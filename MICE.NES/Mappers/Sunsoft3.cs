using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_067
    // Sunsoft-3 (Fantasy Zone II, Mito Koumon). Registers decode address & $F800:
    // - $8800, $9800, $A800, $B800: 2KB CHR banks at $0000, $0800, $1000, $1800.
    // - $C800: IRQ counter, written twice: high byte first, then low byte.
    // - $D800: bit 4 enables counting; the write also resets the high/low toggle and acknowledges the IRQ.
    // - $E800: mirroring (0 = vertical, 1 = horizontal, 2 = one-screen A, 3 = one-screen B).
    // - $F800: 16KB PRG bank at $8000. $C000 is fixed to the last bank.
    // The 16-bit counter counts down every CPU cycle while enabled; going from $0000 to $FFFF raises an IRQ and stops it.
    [Mapper(MemoryMapperIds.SunSoft3)]
    public partial class Sunsoft3 : BankedMapper
    {
        private bool isIRQEnabled;
        private bool isLowByteNext;
        private int irqCounter;

        public Sunsoft3(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.SunSoft3)
            : base(cartridge, id)
        {
            this.SelectProgram16K(0, 0);
            this.SelectProgram16K(1, -1);
        }

        public override bool WatchesCPUCycles => true;

        public override void OnCPUCycle()
        {
            if (this.isIRQEnabled)
            {
                this.irqCounter = (this.irqCounter - 1) & 0xFFFF;
                if (this.irqCounter == 0xFFFF)
                {
                    this.isIRQEnabled = false;
                    this.IRQLine = true;
                }
            }
        }

        protected override void WriteRegister(int address, byte value)
        {
            switch (address & 0xF800)
            {
                case 0x8800:
                    this.SelectCharacter2K(0, value);
                    break;
                case 0x9800:
                    this.SelectCharacter2K(1, value);
                    break;
                case 0xA800:
                    this.SelectCharacter2K(2, value);
                    break;
                case 0xB800:
                    this.SelectCharacter2K(3, value);
                    break;
                case 0xC800:
                    this.irqCounter = this.isLowByteNext
                        ? (this.irqCounter & 0xFF00) | value
                        : (this.irqCounter & 0x00FF) | (value << 8);
                    this.isLowByteNext = !this.isLowByteNext;
                    break;
                case 0xD800:
                    this.isIRQEnabled = (value & 0x10) != 0;
                    this.isLowByteNext = false;
                    this.IRQLine = false;
                    break;
                case 0xE800:
                    this.SetMirroring((value & 0x03) switch
                    {
                        0 => NametableMirroring.Vertical,
                        1 => NametableMirroring.Horizontal,
                        2 => NametableMirroring.ScreenA,
                        _ => NametableMirroring.ScreenB,
                    });
                    break;
                case 0xF800:
                    this.SelectProgram16K(0, value);
                    break;
            }
        }
    }
}
