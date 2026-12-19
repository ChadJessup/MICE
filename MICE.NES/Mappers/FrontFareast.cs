using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_006 , _008 , _017
    // Front Fareast (FFE) copier modes, used by hacked dumps made for FFE disk copiers (most have a 512-byte trainer).
    // All three share these expansion-area registers:
    // - $42FE: bit 4 one-screen page (0 = A, 1 = B); bit 7 clear selects the "alternate" banking mode of mapper 6.
    // - $42FF: bit 4 mirroring (0 = vertical, 1 = horizontal).
    // - $4501: IRQ disable (and acknowledge); $4502/$4503: IRQ counter low/high, $4503 also enables it (and acknowledges).
    //   The 16-bit counter counts up every CPU cycle while enabled; when it wraps to 0 it raises an IRQ and stops.
    // Banking:
    // - Mapper 6 (F4xxx): $8000-$FFFF selects CHR (bits 0-1) and, with CHR-RAM or the alternate mode, the 16KB PRG bank at
    //   $8000 (bits 2-7); $C000 is fixed to bank 7. 32KB CHR-RAM.
    // - Mapper 8 (F3xxx): $8000-$FFFF bits 0-2 select the 8KB CHR bank and bits 3-7 the 16KB PRG bank at $8000; $C000 is
    //   fixed to bank 1.
    // - Mapper 17 (F8xxx): $4504-$4507 select the four 8KB PRG banks and $4510-$4517 the eight 1KB CHR banks.
    [Mapper(MemoryMapperIds.F4xxx)]
    [Mapper(MemoryMapperIds.F3xxx)]
    [Mapper(MemoryMapperIds.F8xxx)]
    public partial class FrontFareast : BankedMapper
    {
        private readonly MemoryMapperIds id;

        private bool isAlternateMode = true;
        private bool isIRQEnabled;
        private int irqCounter;

        public FrontFareast(NESCartridge cartridge, MemoryMapperIds id)
            : base(cartridge, id, characterRAMSize: 0x8000)
        {
            this.id = id;

            switch (id)
            {
                case MemoryMapperIds.F4xxx:
                    this.SelectProgram16K(0, 0);
                    this.SelectProgram16K(1, 7);
                    break;
                case MemoryMapperIds.F3xxx:
                    this.SelectProgram16K(0, 0);
                    this.SelectProgram16K(1, 1);
                    break;
            }
        }

        public override bool UsesExpansionArea => true;

        public override bool WatchesCPUCycles => true;

        public override void OnCPUCycle()
        {
            if (this.isIRQEnabled)
            {
                this.irqCounter = (this.irqCounter + 1) & 0xFFFF;
                if (this.irqCounter == 0)
                {
                    this.isIRQEnabled = false;
                    this.IRQLine = true;
                }
            }
        }

        protected override void WriteLow(int address, byte value)
        {
            switch (address)
            {
                case 0x42FE:
                    this.isAlternateMode = (value & 0x80) == 0;
                    this.SetMirroring((value & 0x10) != 0 ? NametableMirroring.ScreenB : NametableMirroring.ScreenA);
                    break;
                case 0x42FF:
                    this.SetMirroring((value & 0x10) != 0 ? NametableMirroring.Horizontal : NametableMirroring.Vertical);
                    break;
                case 0x4501:
                    this.isIRQEnabled = false;
                    this.IRQLine = false;
                    break;
                case 0x4502:
                    this.irqCounter = (this.irqCounter & 0xFF00) | value;
                    this.IRQLine = false;
                    break;
                case 0x4503:
                    this.irqCounter = (this.irqCounter & 0x00FF) | (value << 8);
                    this.isIRQEnabled = true;
                    this.IRQLine = false;
                    break;
                default:
                    if (this.id == MemoryMapperIds.F8xxx && address >= 0x4504 && address <= 0x4507)
                    {
                        this.SelectProgram8K(address - 0x4504, value);
                    }
                    else if (this.id == MemoryMapperIds.F8xxx && address >= 0x4510 && address <= 0x4517)
                    {
                        this.SelectCharacter1K(address - 0x4510, value);
                    }
                    else
                    {
                        this.WriteProgramRAM(address, value);
                    }

                    break;
            }
        }

        protected override void WriteRegister(int address, byte value)
        {
            switch (this.id)
            {
                case MemoryMapperIds.F4xxx:
                    if (this.isCharacterRAM || this.isAlternateMode)
                    {
                        this.SelectProgram16K(0, value >> 2);
                    }

                    this.SelectCharacter8K(value & 0x03);
                    break;
                case MemoryMapperIds.F3xxx:
                    this.SelectProgram16K(0, value >> 3);
                    this.SelectCharacter8K(value & 0x07);
                    break;
            }
        }
    }
}
