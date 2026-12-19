using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_012
    // Mapper 12 today is the Gouder 37017 board (Dragon Ball Z 5, Master Fighter II): an MMC3 clone with a register at
    // $4100-$5FFF that adds CHR address line A18, so it can reach 512KB of CHR-ROM. Bit 0 sets A18 for the 1KB banks at
    // $0000-$0FFF, bit 4 for those at $1000-$1FFF. (The older meaning of 12, the FFE F6xxx copier mode, isn't supported.)
    [Mapper(MemoryMapperIds.F6xxx)]
    public class GouderMMC3 : MMC3
    {
        private int highCharacterBits;

        public GouderMMC3(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.F6xxx)
            : base(cartridge, id)
        {
        }

        public override bool UsesExpansionArea => true;

        // The CHR offsets this register changes are saved by MMC3.
        public override void SaveState(MICE.Common.SaveStates.StateWriter writer)
        {
            base.SaveState(writer);
            writer.Write(this.highCharacterBits);
        }

        public override void LoadState(ref MICE.Common.SaveStates.StateReader reader)
        {
            base.LoadState(ref reader);
            this.highCharacterBits = reader.ReadInt32();
        }

        public override byte ReadByte(int address)
            => address >= 0x4020 && address < 0x6000 ? this.ReadOpenBus() : base.ReadByte(address);

        public override void Write(int address, byte value)
        {
            if (address >= 0x4100 && address < 0x6000)
            {
                this.highCharacterBits = value;
                this.UpdateBanks();
            }
            else
            {
                base.Write(address, value);
            }
        }

        protected override void UpdateBanks()
        {
            base.UpdateBanks();

            for (int slot = 0; slot < 8; slot++)
            {
                var isHigh = (this.highCharacterBits & (slot < 4 ? 0x01 : 0x10)) != 0;
                if (isHigh)
                {
                    this.characterOffsets[slot] = this.CharacterOffset((this.characterOffsets[slot] / 0x400) + 0x100);
                }
            }
        }
    }
}
