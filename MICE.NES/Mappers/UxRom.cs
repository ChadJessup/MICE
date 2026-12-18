using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    [Mapper(MemoryMapperIds.UNROM)]
    public class UNROM : NROM
    {
        public UNROM(NESCartridge cartridge, MemoryMapperIds memoryMapperIds)
            : base(cartridge, MemoryMapperIds.UNROM)
        {
        }

        public override void Write(int index, byte value)
        {
            // Any write to $8000-$FFFF selects the 16KB PRG-ROM bank at $8000. $C000 stays fixed to the last bank.
            if (index >= 0x8000)
            {
                var newBank = (value & 0x0F) % this.cartridge.ProgramROMBanks.Count;

                this.programROMFirstBank = this.cartridge.ProgramROMBanks[newBank];
                return;
            }

            base.Write(index, value);
        }
    }
}
