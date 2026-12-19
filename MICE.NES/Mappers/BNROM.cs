using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_034
    // Mapper 34 is two unrelated boards:
    // - BNROM (Deadly Towers): $8000-$FFFF selects the 32KB PRG bank (with bus conflicts); 8KB CHR-RAM.
    // - NINA-001 (Impossible Mission II): $7FFD selects the 32KB PRG bank, $7FFE and $7FFF the 4KB CHR-ROM banks at
    //   $0000 and $1000; the writes also land in the 8KB PRG-RAM.
    // Submapper 1 is NINA-001 and 2 is BNROM; without one, a board with more than 8KB of CHR-ROM is taken as NINA-001.
    [Mapper(MemoryMapperIds.ROM32KB)]
    public class BNROM : BankedMapper
    {
        private readonly bool isNINA001;

        public BNROM(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.ROM32KB)
            : base(cartridge, id)
        {
            this.isNINA001 = cartridge.Submapper switch
            {
                1 => true,
                2 => false,
                _ => !this.isCharacterRAM && this.characterMemory.Length > 0x2000,
            };

            this.SelectProgram32K(0);
            if (this.isNINA001)
            {
                this.SelectCharacter4K(0, 0);
                this.SelectCharacter4K(1, 1);
            }
        }

        protected override void WriteRegister(int address, byte value)
        {
            if (!this.isNINA001)
            {
                this.SelectProgram32K(this.WithBusConflict(address, value));
            }
        }

        protected override void WriteLow(int address, byte value)
        {
            this.WriteProgramRAM(address, value);

            if (!this.isNINA001)
            {
                return;
            }

            switch (address)
            {
                case 0x7FFD:
                    this.SelectProgram32K(value & 0x01);
                    break;
                case 0x7FFE:
                    this.SelectCharacter4K(0, value & 0x0F);
                    break;
                case 0x7FFF:
                    this.SelectCharacter4K(1, value & 0x0F);
                    break;
            }
        }
    }
}
