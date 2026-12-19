using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/Color_Dreams
    // One register at $8000-$FFFF (with bus conflicts): bits 0-1 select the 32KB PRG bank, bits 4-7 the 8KB CHR bank.
    // Mirroring is fixed by the board.
    [Mapper(MemoryMapperIds.ColorDreams)]
    public class ColorDreams : BankedMapper
    {
        public ColorDreams(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.ColorDreams)
            : base(cartridge, id)
        {
            this.hasProgramRAM = false;
            this.SelectProgram32K(0);
        }

        protected override void WriteRegister(int address, byte value)
        {
            value = this.WithBusConflict(address, value);
            this.SelectProgram32K(value & 0x03);
            this.SelectCharacter8K(value >> 4);
        }
    }
}
