using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/GxROM
    // One register at $8000-$FFFF: bits 4-5 select the 32KB PRG-ROM bank, bits 0-1 the 8KB CHR-ROM bank. Mirroring is
    // fixed by the board, and the ROM drives the data bus during the write too (bus conflict: the value is ANDed with it).
    [Mapper(MemoryMapperIds.GNROM)]
    public class GNROM : NROM
    {
        public GNROM(NESCartridge cartridge, MemoryMapperIds memoryMapperIds = MemoryMapperIds.GNROM)
            : base(cartridge, MemoryMapperIds.GNROM)
        {
            this.SelectBanks(0);
        }

        public override void Write(int index, byte value)
        {
            if (index >= 0x8000)
            {
                this.SelectBanks((byte)(value & this.ReadByte(index)));
                return;
            }

            base.Write(index, value);
        }

        private void SelectBanks(byte value)
        {
            // PRG-ROM is stored in 16KB banks: a 32KB bank is two of them.
            var programBanks = this.cartridge.ProgramROMBanks;
            var bank32 = ((value >> 4) & 0x03) * 2;
            this.programROMFirstBank = programBanks[bank32 % programBanks.Count];
            this.programROMLastBank = programBanks[(bank32 + 1) % programBanks.Count];

            var characterBanks = this.cartridge.CharacterRomBanks;
            this.characterBank = characterBanks[(value & 0x03) % characterBanks.Count];
        }
    }
}
