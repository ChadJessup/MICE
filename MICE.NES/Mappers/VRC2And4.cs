using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/VRC2_and_VRC4
    // Konami VRC2 and VRC4. Each register is a base address ($8000, $9000, ... $F000) plus a 2-bit offset that comes from
    // two CPU address lines, and which two depends on the board:
    // - Mapper 21: VRC4a (A1, A2) and VRC4c (A6, A7).
    // - Mapper 22: VRC2a (A1, A0), whose CHR banks are in 2KB units (the low bit is dropped).
    // - Mapper 23: VRC4f and VRC2b (A0, A1), VRC4e (A2, A3).
    // - Mapper 25: VRC4b and VRC2c (A1, A0), VRC4d (A3, A2).
    // A NES 2.0 submapper names the variant; otherwise both candidate lines are ORed together, which works for every
    // board because games only use one pair. Registers (offsets 0-3):
    // - $8000: PRG bank (8KB) at $8000, or $C000 in swap mode. $A000: PRG bank at $A000. The remaining 8KB windows are the
    //   second-to-last bank and the last bank.
    // - $9000 (and $9001): mirroring (VRC4: 0 = vertical, 1 = horizontal, 2 = one-screen A, 3 = one-screen B; VRC2: bit 0 only).
    // - $9002 (VRC4): bit 1 PRG swap mode.
    // - $B000-$E003: CHR banks 0-7, each as a low nibble (even offset) and high bits (odd offset).
    // - $F000/$F001: IRQ latch low/high nibble, $F002: IRQ control, $F003: IRQ acknowledge (VRC4 only).
    // VRC2 boards without PRG-RAM have a one-bit latch at $6000 (for copy protection); the 8KB PRG-RAM stands in for it.
    [Mapper(MemoryMapperIds.VRC4a)]
    [Mapper(MemoryMapperIds.VRC2a)]
    [Mapper(MemoryMapperIds.VRC2a2)]
    [Mapper(MemoryMapperIds.VRC4b)]
    public partial class VRC2And4 : BankedMapper
    {
        private readonly bool isVRC2;
        private readonly bool isCharacter2KUnits;

        // Which address bits make register offset bit 0 and bit 1.
        private readonly int offsetBit0Mask;
        private readonly int offsetBit1Mask;

        private readonly VRCIRQ irq = new VRCIRQ();
        private readonly int[] characterBanks = new int[8];
        private int programBank0;
        private bool isProgramSwapMode;

        public VRC2And4(NESCartridge cartridge, MemoryMapperIds id)
            : base(cartridge, id)
        {
            var submapper = cartridge.Submapper;
            switch (id)
            {
                case MemoryMapperIds.VRC4a:
                    (this.offsetBit0Mask, this.offsetBit1Mask) = submapper switch
                    {
                        1 => (0x02, 0x04),
                        2 => (0x40, 0x80),
                        _ => (0x42, 0x84),
                    };
                    break;
                case MemoryMapperIds.VRC2a:
                    (this.offsetBit0Mask, this.offsetBit1Mask) = (0x02, 0x01);
                    this.isVRC2 = true;
                    this.isCharacter2KUnits = true;
                    break;
                case MemoryMapperIds.VRC2a2:
                    (this.offsetBit0Mask, this.offsetBit1Mask) = submapper switch
                    {
                        1 or 3 => (0x01, 0x02),
                        2 => (0x04, 0x08),
                        _ => (0x05, 0x0A),
                    };
                    this.isVRC2 = submapper == 3;
                    break;
                default:
                    (this.offsetBit0Mask, this.offsetBit1Mask) = submapper switch
                    {
                        1 or 3 => (0x02, 0x01),
                        2 => (0x08, 0x04),
                        _ => (0x0A, 0x05),
                    };
                    this.isVRC2 = submapper == 3;
                    break;
            }

            this.UpdateProgramBanks();
        }

        public override bool WatchesCPUCycles => !this.isVRC2;

        public override void OnCPUCycle()
        {
            this.irq.Clock();
            this.IRQLine = this.irq.IRQLine;
        }

        protected override void WriteRegister(int address, byte value)
        {
            var offset = ((address & this.offsetBit0Mask) != 0 ? 1 : 0) | ((address & this.offsetBit1Mask) != 0 ? 2 : 0);
            var register = (address & 0xF000) | offset;

            switch (address & 0xF000)
            {
                case 0x8000:
                    this.programBank0 = value & 0x1F;
                    this.UpdateProgramBanks();
                    return;
                case 0x9000:
                    if (this.isVRC2)
                    {
                        this.SetMirroring((value & 0x01) != 0 ? NametableMirroring.Horizontal : NametableMirroring.Vertical);
                    }
                    else if (offset <= 1)
                    {
                        this.SetMirroring((value & 0x03) switch
                        {
                            0 => NametableMirroring.Vertical,
                            1 => NametableMirroring.Horizontal,
                            2 => NametableMirroring.ScreenA,
                            _ => NametableMirroring.ScreenB,
                        });
                    }
                    else if (offset == 2)
                    {
                        this.isProgramSwapMode = (value & 0x02) != 0;
                        this.UpdateProgramBanks();
                    }

                    return;
                case 0xA000:
                    this.SelectProgram8K(1, value & 0x1F);
                    return;
                case 0xF000:
                    if (!this.isVRC2)
                    {
                        switch (offset)
                        {
                            case 0: this.irq.WriteLatchLow(value); break;
                            case 1: this.irq.WriteLatchHigh(value); break;
                            case 2: this.irq.WriteControl(value); break;
                            default: this.irq.Acknowledge(); break;
                        }

                        this.IRQLine = this.irq.IRQLine;
                    }

                    return;
            }

            // $B000-$E003: CHR bank (register - $B000) / 2, low nibble at even offsets, high bits at odd ones.
            var bank = (((register >> 12) - 0x0B) * 2) + (offset >> 1);
            this.characterBanks[bank] = (offset & 0x01) == 0
                ? (this.characterBanks[bank] & 0x1F0) | (value & 0x0F)
                : (this.characterBanks[bank] & 0x00F) | ((value & 0x1F) << 4);

            this.SelectCharacter1K(bank, this.isCharacter2KUnits ? this.characterBanks[bank] >> 1 : this.characterBanks[bank]);
        }

        private void UpdateProgramBanks()
        {
            this.SelectProgram8K(this.isProgramSwapMode ? 2 : 0, this.programBank0);
            this.SelectProgram8K(this.isProgramSwapMode ? 0 : 2, -2);
            this.SelectProgram8K(3, -1);
        }
    }
}
