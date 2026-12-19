using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_071
    // Camerica BF9093/BF9097: $C000-$FFFF selects the 16KB PRG bank at $8000, $C000 is fixed to the last bank, 8KB CHR-RAM.
    // The BF9097 (Fire Hawk, submapper 1) also has a one-screen mirroring bit at $8000-$9FFF bit 4. Without a submapper the
    // mirroring register is enabled by the first write to $9000-$9FFF, which BF9093 games don't make.
    [Mapper(MemoryMapperIds.Camerica)]
    public partial class Camerica : BankedMapper
    {
        private bool hasMirroringControl;

        public Camerica(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.Camerica)
            : base(cartridge, id)
        {
            this.hasProgramRAM = false;
            this.hasMirroringControl = cartridge.Submapper == 1;
            this.SelectProgram16K(0, 0);
            this.SelectProgram16K(1, -1);

            if (this.hasMirroringControl)
            {
                this.SetMirroring(NametableMirroring.ScreenA);
            }
        }

        protected override void WriteRegister(int address, byte value)
        {
            if (address >= 0xC000)
            {
                this.SelectProgram16K(0, value);
            }
            else if (address >= 0x9000 && address < 0xA000)
            {
                this.hasMirroringControl = true;
            }

            if (this.hasMirroringControl && address < 0xA000)
            {
                this.SetMirroring((value & 0x10) != 0 ? NametableMirroring.ScreenB : NametableMirroring.ScreenA);
            }
        }
    }
}
