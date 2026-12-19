using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_032
    // Irem G-101 (Image Fight, Kaiketsu Yanchamaru 2):
    // - $8000-$8007: PRG bank 0 (8KB), at $8000 or, in PRG mode 1, at $C000.
    // - $9000-$9007: bit 0 mirroring (0 = vertical, 1 = horizontal), bit 1 PRG mode (0: $C000 is fixed to the
    //   second-to-last bank; 1: $8000 is).
    // - $A000-$A007: PRG bank 1 (8KB) at $A000. $E000 is fixed to the last bank.
    // - $B000-$B007: the eight 1KB CHR banks.
    // Submapper 1 (Major League) has one-screen mirroring and ignores $9000.
    [Mapper(MemoryMapperIds.G101)]
    public partial class IremG101 : BankedMapper
    {
        private readonly bool isMajorLeague;
        private int programBank0;
        private bool isProgramMode1;

        public IremG101(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.G101)
            : base(cartridge, id)
        {
            this.isMajorLeague = cartridge.Submapper == 1;
            if (this.isMajorLeague)
            {
                this.SetMirroring(NametableMirroring.ScreenA);
            }

            this.UpdateProgramBanks();
        }

        protected override void WriteRegister(int address, byte value)
        {
            switch (address & 0xF000)
            {
                case 0x8000:
                    this.programBank0 = value & 0x1F;
                    this.UpdateProgramBanks();
                    break;
                case 0x9000:
                    if (!this.isMajorLeague)
                    {
                        this.SetMirroring((value & 0x01) != 0 ? NametableMirroring.Horizontal : NametableMirroring.Vertical);
                        this.isProgramMode1 = (value & 0x02) != 0;
                        this.UpdateProgramBanks();
                    }

                    break;
                case 0xA000:
                    this.SelectProgram8K(1, value & 0x1F);
                    break;
                case 0xB000:
                    this.SelectCharacter1K(address & 0x07, value);
                    break;
            }
        }

        private void UpdateProgramBanks()
        {
            this.SelectProgram8K(this.isProgramMode1 ? 2 : 0, this.programBank0);
            this.SelectProgram8K(this.isProgramMode1 ? 0 : 2, -2);
        }
    }
}
