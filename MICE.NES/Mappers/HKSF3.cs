using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_091
    // HK-SF3 (pirate Street Fighter III, Mortal Kombat II): registers at $6000-$7FFF, decoded by address & $F003.
    // - $6000-$6003: 2KB CHR banks at $0000, $0800, $1000, $1800.
    // - $7000/$7001: 8KB PRG banks at $8000/$A000. $C000 and $E000 are fixed to the last two banks.
    // - $7002: IRQ disable (and acknowledge). $7003: IRQ enable.
    // The IRQ counts scanlines through PPU A12 rises like an MMC3 with its latch fixed at 7: an IRQ every 8 scanlines.
    [Mapper(MemoryMapperIds.HKSF3)]
    public partial class HKSF3 : BankedMapper
    {
        /// <summary>
        /// About 3 CPU cycles of A12 low (in PPU dots) before a rise counts, as on the MMC3.
        /// </summary>
        private const int A12LowDotsToClock = 10;

        private bool isIRQEnabled;
        private int irqCounter;
        private long a12LowSinceDot = long.MinValue / 2;

        public HKSF3(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.HKSF3)
            : base(cartridge, id)
        {
            this.hasProgramRAM = false;
            this.SelectProgram8K(0, 0);
            this.SelectProgram8K(1, 1);
        }

        public override bool WatchesPPUA12 => true;

        public override void OnPPUA12Changed(bool isHigh)
        {
            var dot = this.PPUDot?.Invoke() ?? 0;
            if (!isHigh)
            {
                this.a12LowSinceDot = dot;
                return;
            }

            if (dot - this.a12LowSinceDot <= A12LowDotsToClock || !this.isIRQEnabled)
            {
                return;
            }

            this.irqCounter++;
            if (this.irqCounter >= 8)
            {
                this.irqCounter = 0;
                this.IRQLine = true;
            }
        }

        protected override void WriteRegister(int address, byte value)
        {
        }

        protected override void WriteLow(int address, byte value)
        {
            switch (address & 0xF003)
            {
                case 0x6000:
                case 0x6001:
                case 0x6002:
                case 0x6003:
                    this.SelectCharacter2K(address & 0x03, value);
                    break;
                case 0x7000:
                case 0x7001:
                    this.SelectProgram8K(address & 0x01, value & 0x0F);
                    break;
                case 0x7002:
                    this.isIRQEnabled = false;
                    this.irqCounter = 0;
                    this.IRQLine = false;
                    break;
                case 0x7003:
                    this.isIRQEnabled = true;
                    break;
            }
        }
    }
}
