using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_018
    // Jaleco SS 88006 (Magic John, Pizza Pop!, Ninja Jajamaru). Banks are written a nibble at a time; registers decode
    // address & $F003:
    // - $8000/$8001, $8002/$8003, $9000/$9001: 8KB PRG banks at $8000, $A000, $C000 (low, high nibble). $E000 is fixed to
    //   the last bank.
    // - $9002: bit 0 PRG-RAM enable, bit 1 PRG-RAM write enable.
    // - $A000-$D003: CHR banks 0-7 (1KB), low nibble at even addresses, high nibble at odd ones.
    // - $E000-$E003: IRQ reload value, lowest nibble first.
    // - $F000: reload the counter (and acknowledge). $F001: bit 0 enable, bits 1-3 counter width (bit 3: 4 bits, bit 2:
    //   8 bits, bit 1: 12 bits, none: 16 bits); acknowledges. $F002: mirroring (0 = horizontal, 1 = vertical, 2 = one-screen
    //   A, 3 = one-screen B).
    // The counter counts down every CPU cycle while enabled, only in its low bits (by the width); reaching 0 raises an IRQ.
    [Mapper(MemoryMapperIds.SS8806)]
    public partial class JalecoSS88006 : BankedMapper
    {
        private static readonly int[] CounterMasks = { 0xFFFF, 0x0FFF, 0x00FF, 0x000F };

        private readonly int[] programBanks = new int[3];
        private readonly int[] characterBanks = new int[8];

        private int irqReloadValue;
        private int irqCounter;
        private int irqCounterMask = 0xFFFF;
        private bool isIRQEnabled;

        public JalecoSS88006(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.SS8806)
            : base(cartridge, id)
        {
            this.isProgramRAMEnabled = false;
            this.isProgramRAMWritable = false;
        }

        public override bool WatchesCPUCycles => true;

        public override void OnCPUCycle()
        {
            if (!this.isIRQEnabled)
            {
                return;
            }

            var counter = (this.irqCounter & this.irqCounterMask) - 1;
            if (counter == 0)
            {
                this.IRQLine = true;
            }

            this.irqCounter = (this.irqCounter & ~this.irqCounterMask) | (counter & this.irqCounterMask);
        }

        protected override void WriteRegister(int address, byte value)
        {
            var register = address & 0xF003;
            var isHighNibble = (register & 0x01) != 0;
            var nibble = value & 0x0F;

            if (register >= 0xA000 && register <= 0xD003)
            {
                var bank = (((register >> 12) - 0x0A) * 2) + ((register >> 1) & 0x01);
                this.characterBanks[bank] = SetNibble(this.characterBanks[bank], nibble, isHighNibble);
                this.SelectCharacter1K(bank, this.characterBanks[bank]);
                return;
            }

            switch (register)
            {
                case 0x8000:
                case 0x8001:
                case 0x8002:
                case 0x8003:
                case 0x9000:
                case 0x9001:
                    var slot = register >= 0x9000 ? 2 : (register >> 1) & 0x01;
                    this.programBanks[slot] = SetNibble(this.programBanks[slot], nibble, isHighNibble);
                    this.SelectProgram8K(slot, this.programBanks[slot]);
                    break;
                case 0x9002:
                    this.isProgramRAMEnabled = (value & 0x01) != 0;
                    this.isProgramRAMWritable = (value & 0x02) != 0;
                    break;
                case 0xE000:
                case 0xE001:
                case 0xE002:
                case 0xE003:
                    var shift = (register & 0x03) * 4;
                    this.irqReloadValue = (this.irqReloadValue & ~(0x0F << shift)) | (nibble << shift);
                    break;
                case 0xF000:
                    this.irqCounter = this.irqReloadValue;
                    this.IRQLine = false;
                    break;
                case 0xF001:
                    this.isIRQEnabled = (value & 0x01) != 0;
                    this.irqCounterMask = (value & 0x08) != 0 ? CounterMasks[3]
                        : (value & 0x04) != 0 ? CounterMasks[2]
                        : (value & 0x02) != 0 ? CounterMasks[1]
                        : CounterMasks[0];
                    this.IRQLine = false;
                    break;
                case 0xF002:
                    this.SetMirroring((value & 0x03) switch
                    {
                        0 => NametableMirroring.Horizontal,
                        1 => NametableMirroring.Vertical,
                        2 => NametableMirroring.ScreenA,
                        _ => NametableMirroring.ScreenB,
                    });
                    break;
                case 0xF003:
                    // TODO(port): the uPD7755/7756 ADPCM speech chip some boards have; its samples live in a ROM that
                    // ROM dumps don't include, so there is nothing to play.
                    break;
            }
        }

        private static int SetNibble(int current, int nibble, bool isHighNibble)
            => isHighNibble ? (current & 0x0F) | (nibble << 4) : (current & 0xF0) | nibble;
    }
}
