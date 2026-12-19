using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_068
    // Sunsoft-4 (After Burner, Maharaja): can show CHR-ROM as nametables.
    // - $8000, $9000, $A000, $B000: 2KB CHR banks at $0000, $0800, $1000, $1800.
    // - $C000/$D000: the two 1KB CHR-ROM banks used as nametables (bit 7 is always set: banks $80-$FF).
    // - $E000: bits 0-1 mirroring (0 = vertical, 1 = horizontal, 2 = one-screen A, 3 = one-screen B), bit 4 nametables
    //   come from CHR-ROM (the two banks above, arranged by the mirroring) instead of nametable RAM.
    // - $F000: bits 0-3 16KB PRG bank at $8000, bit 4 enables PRG-RAM. $C000 is fixed to the last bank.
    [Mapper(MemoryMapperIds.SunSoft4)]
    public partial class Sunsoft4 : BankedMapper
    {
        private readonly int[] nametableBanks = { 0x80, 0x80 };
        private int mirroring;
        private bool isNametableROM;

        public Sunsoft4(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.SunSoft4)
            : base(cartridge, id)
        {
            this.isProgramRAMEnabled = false;
            this.SelectProgram16K(0, 0);
            this.SelectProgram16K(1, -1);
            this.mirroring = cartridge.MirroringMode == MirroringMode.Vertical ? 0 : 1;
            this.UpdateNametables();
        }

        protected override void WriteRegister(int address, byte value)
        {
            switch (address & 0xF000)
            {
                case 0x8000:
                case 0x9000:
                case 0xA000:
                case 0xB000:
                    this.SelectCharacter2K((address >> 12) & 0x03, value);
                    break;
                case 0xC000:
                case 0xD000:
                    this.nametableBanks[(address >> 12) & 0x01] = value | 0x80;
                    this.UpdateNametables();
                    break;
                case 0xE000:
                    this.mirroring = value & 0x03;
                    this.isNametableROM = (value & 0x10) != 0;
                    this.UpdateNametables();
                    break;
                case 0xF000:
                    this.SelectProgram16K(0, value & 0x0F);
                    this.isProgramRAMEnabled = (value & 0x10) != 0;
                    break;
            }
        }

        private void UpdateNametables()
        {
            // Which of the two pages each nametable shows, for each mirroring.
            var pages = this.mirroring switch
            {
                0 => new[] { 0, 1, 0, 1 },
                1 => new[] { 0, 0, 1, 1 },
                2 => new[] { 0, 0, 0, 0 },
                _ => new[] { 1, 1, 1, 1 },
            };

            for (int i = 0; i < 4; i++)
            {
                if (this.isNametableROM)
                {
                    this.SelectNametableToCharacter(i, this.nametableBanks[pages[i]]);
                }
                else
                {
                    this.SelectNametable(i, pages[i]);
                }
            }
        }
    }
}
