using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_078
    // Irem/Jaleco 74HC161/32 boards: one register at $8000-$FFFF (with bus conflicts). Bits 0-2 select the 16KB PRG bank
    // at $8000 ($C000 is fixed to the last), bits 4-7 the 8KB CHR bank, and bit 3 the mirroring, which differs by board:
    // - Cosmo Carrier (JF-16, submapper 1): one-screen, 0 = page A, 1 = page B.
    // - Holy Diver (IF-12, submapper 3): 0 = horizontal, 1 = vertical.
    // Old headers mark Holy Diver by setting the four-screen bit, so that is taken as submapper 3.
    [Mapper(MemoryMapperIds.Irem74HC16132)]
    public class Irem74HC161 : BankedMapper
    {
        private readonly bool isHolyDiver;

        public Irem74HC161(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.Irem74HC16132)
            : base(cartridge, id)
        {
            this.hasProgramRAM = false;
            this.isHolyDiver = cartridge.Submapper == 3 || (cartridge.Submapper == 0 && cartridge.MirroringMode == MirroringMode.FourScreen);
            this.SelectProgram16K(0, 0);
            this.SelectProgram16K(1, -1);
            this.WriteRegister(0x8000, 0);
        }

        protected override void WriteRegister(int address, byte value)
        {
            value = this.WithBusConflict(address, value);
            this.SelectProgram16K(0, value & 0x07);
            this.SelectCharacter8K(value >> 4);

            var bit3 = (value & 0x08) != 0;
            this.SetMirroring(this.isHolyDiver
                ? (bit3 ? NametableMirroring.Vertical : NametableMirroring.Horizontal)
                : (bit3 ? NametableMirroring.ScreenB : NametableMirroring.ScreenA));
        }
    }
}
