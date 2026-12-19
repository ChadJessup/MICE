using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_033
    // Taito TC0190/TC0350 (Akira, Don Doko Don, Sweet Home). Registers decode address & $A003:
    // - $8000: bits 0-5 PRG bank (8KB) at $8000, bit 6 mirroring (0 = vertical, 1 = horizontal).
    // - $8001: PRG bank at $A000. $C000 and $E000 are fixed to the last two banks.
    // - $8002/$8003: 2KB CHR banks at $0000/$0800. $A000-$A003: 1KB CHR banks at $1000-$1C00.
    [Mapper(MemoryMapperIds.TC0190)]
    public class TaitoTC0190 : BankedMapper
    {
        public TaitoTC0190(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.TC0190)
            : base(cartridge, id)
        {
            this.hasProgramRAM = false;
        }

        protected override void WriteRegister(int address, byte value)
        {
            switch (address & 0xA003)
            {
                case 0x8000:
                    this.SelectProgram8K(0, value & 0x3F);
                    this.SetMirroring((value & 0x40) != 0 ? NametableMirroring.Horizontal : NametableMirroring.Vertical);
                    break;
                case 0x8001:
                    this.SelectProgram8K(1, value & 0x3F);
                    break;
                case 0x8002:
                    this.SelectCharacter2K(0, value);
                    break;
                case 0x8003:
                    this.SelectCharacter2K(1, value);
                    break;
                default:
                    this.SelectCharacter1K(4 + (address & 0x03), value);
                    break;
            }
        }
    }
}
