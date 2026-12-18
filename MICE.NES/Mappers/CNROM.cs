using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    [Mapper(MemoryMapperIds.CNROM)]
    public class CNROM : NROM
    {
        public CNROM(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.CNROM)
            : base(cartridge, id)
        {
        }

        public override void Write(int index, byte value)
        {
            // Any write to $8000-$FFFF selects the 8KB CHR-ROM bank.
            if (index >= 0x8000)
            {
                this.characterBank = this.cartridge.CharacterRomBanks[value % this.cartridge.CharacterRomBanks.Count];
                return;
            }

            base.Write(index, value);
        }
    }
}
