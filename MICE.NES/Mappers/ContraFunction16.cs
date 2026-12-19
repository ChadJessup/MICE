using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_015
    // 100-in-1 Contra Function 16 multicart: writes to $8000-$FFFF. Address bits 0-1 pick the PRG mode, value bits 0-5 the
    // 16KB bank B, bit 6 the mirroring (1 = horizontal) and bit 7 the 8KB half (p) for mode 2. 8KB CHR-RAM, write
    // protected in modes 0 and 3.
    // - Mode 0: 32KB, $8000 = B, $C000 = B | 1.
    // - Mode 1: $8000 = B, $C000 = B | 7 (UNROM-like).
    // - Mode 2: 8KB bank (B * 2 + p) in all four windows.
    // - Mode 3: 16KB bank B mirrored at $8000 and $C000.
    [Mapper(MemoryMapperIds.OneHundredInOne)]
    public class ContraFunction16 : BankedMapper
    {
        public ContraFunction16(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.OneHundredInOne)
            : base(cartridge, id)
        {
            this.WriteRegister(0x8000, 0);
        }

        protected override void WriteRegister(int address, byte value)
        {
            var mode = address & 0x03;
            var bank = value & 0x3F;

            switch (mode)
            {
                case 0:
                    this.SelectProgram16K(0, bank);
                    this.SelectProgram16K(1, bank | 1);
                    break;
                case 1:
                    this.SelectProgram16K(0, bank);
                    this.SelectProgram16K(1, bank | 7);
                    break;
                case 2:
                    var bank8K = (bank << 1) | (value >> 7);
                    for (int i = 0; i < 4; i++)
                    {
                        this.SelectProgram8K(i, bank8K);
                    }

                    break;
                default:
                    this.SelectProgram16K(0, bank);
                    this.SelectProgram16K(1, bank);
                    break;
            }

            this.SetMirroring((value & 0x40) != 0 ? NametableMirroring.Horizontal : NametableMirroring.Vertical);

            var isCharacterWritable = this.isCharacterRAM && (mode == 1 || mode == 2);
            for (int i = 0; i < 8; i++)
            {
                this.isCharacterSlotWritable[i] = isCharacterWritable;
            }
        }
    }
}
