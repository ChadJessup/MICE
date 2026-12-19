using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/MMC2 , https://www.nesdev.org/wiki/MMC4
    // MMC2 (Punch-Out!!) and MMC4 (Fire Emblem, Famicom Wars): each 4KB CHR half has two banks, $FD and $FE, and a latch
    // picks which one shows. The PPU flips a latch by fetching tile $FD or $FE: the latch changes after that fetch, so
    // the tile itself still comes from the old bank.
    // - $A000: PRG bank. MMC2: 8KB at $8000, the last three 8KB banks fixed after it. MMC4: 16KB at $8000, last 16KB fixed.
    // - $B000/$C000: CHR bank for $0000 with latch 0 = $FD/$FE. $D000/$E000: the same for $1000 and latch 1.
    // - $F000: mirroring, 0 = vertical, 1 = horizontal.
    // Latch 0 flips on fetches from $0FD8 ($FD) and $0FE8 ($FE) on MMC2, $0FD8-$0FDF and $0FE8-$0FEF on MMC4; latch 1
    // flips on $1FD8-$1FDF and $1FE8-$1FEF on both. MMC4 boards also have 8KB of PRG-RAM.
    [Mapper(MemoryMapperIds.MMC2)]
    [Mapper(MemoryMapperIds.MMC4)]
    public partial class MMC2 : BankedMapper
    {
        private readonly bool isMMC4;

        // CHR banks: [half, latch], latch 0 = $FD, 1 = $FE.
        private readonly int[,] characterBanks = new int[2, 2];
        private readonly int[] latches = { 1, 1 };

        public MMC2(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.MMC2)
            : base(cartridge, id)
        {
            this.isMMC4 = id == MemoryMapperIds.MMC4;
            this.hasProgramRAM = this.isMMC4 && cartridge.ProgramRAMSize > 0;

            if (this.isMMC4)
            {
                this.SelectProgram16K(0, 0);
                this.SelectProgram16K(1, -1);
            }
            else
            {
                this.SelectProgram8K(0, 0);
                this.SelectProgram8K(1, -3);
                this.SelectProgram8K(2, -2);
                this.SelectProgram8K(3, -1);
            }

            this.UpdateCharacterBanks();
        }

        protected override byte ReadCharacter(int address)
        {
            var value = base.ReadCharacter(address);

            // The latches watch the fetched address, and switch after the fetch.
            var tile = address & 0x0FF8;
            if (tile == 0x0FD8 || tile == 0x0FE8)
            {
                var half = address >> 12;
                if (half == 1 || this.isMMC4 || (address & 0x07) == 0)
                {
                    var latch = tile == 0x0FD8 ? 0 : 1;
                    if (this.latches[half] != latch)
                    {
                        this.latches[half] = latch;
                        this.UpdateCharacterBanks();
                    }
                }
            }

            return value;
        }

        protected override void WriteRegister(int address, byte value)
        {
            switch (address & 0xF000)
            {
                case 0xA000:
                    if (this.isMMC4)
                    {
                        this.SelectProgram16K(0, value & 0x0F);
                    }
                    else
                    {
                        this.SelectProgram8K(0, value & 0x0F);
                    }

                    break;
                case 0xB000:
                    this.characterBanks[0, 0] = value & 0x1F;
                    this.UpdateCharacterBanks();
                    break;
                case 0xC000:
                    this.characterBanks[0, 1] = value & 0x1F;
                    this.UpdateCharacterBanks();
                    break;
                case 0xD000:
                    this.characterBanks[1, 0] = value & 0x1F;
                    this.UpdateCharacterBanks();
                    break;
                case 0xE000:
                    this.characterBanks[1, 1] = value & 0x1F;
                    this.UpdateCharacterBanks();
                    break;
                case 0xF000:
                    this.SetMirroring((value & 0x01) != 0 ? NametableMirroring.Horizontal : NametableMirroring.Vertical);
                    break;
            }
        }

        private void UpdateCharacterBanks()
        {
            this.SelectCharacter4K(0, this.characterBanks[0, this.latches[0]]);
            this.SelectCharacter4K(1, this.characterBanks[1, this.latches[1]]);
        }
    }
}
