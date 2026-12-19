using MICE.Common.Interfaces;
using MICE.Common.Misc;
using MICE.Components.Memory;
using MICE.Nintendo.Interfaces;
using MICE.Nintendo.Loaders;
using System.Runtime.CompilerServices;

namespace MICE.Nintendo.Mappers
{
    public abstract class BaseMapper : MemorySegment, IMemoryManagementController
    {
        protected static class MemoryRanges
        {
            public static Range CharacterROMBanks { get; set; } = new Range(0x0000, 0x1FFF);
            public static Range CharacterROM0 { get; set; } = new Range(0x0000, 0x0FFF);
            public static Range CharacterROM1 { get; set; } = new Range(0x1000, 0x1FFF);

            public static Range Nametables { get; set; } = new Range(0x2000, 0x2FFF);
            public static Range Nametable0 { get; set; } = new Range(0x2000, 0x23FF);
            public static Range Nametable1 { get; set; } = new Range(0x2400, 0x27FF);
            public static Range Nametable2 { get; set; } = new Range(0x2800, 0x2BFF);
            public static Range Nametable3 { get; set; } = new Range(0x2C00, 0x2FFF);

            public static Range ExpansionROM { get; set; } = new Range(0x4020, 0x05FFF);

            // These names are sometimes interchanged, so let's have both.
            public static Range ProgramRAM { get; set; } = new Range(0x6000, 0x7FFF);
            public static Range SRAM { get; set; } = new Range(0x6000, 0x7FFF);

            public static Range ProgramROM { get; set; } = new Range(0x8000, 0xFFFF);

            public static Range ProgramROMLowerBank { get; set; } = new Range(0x8000, 0xBFFF);
            public static Range ProgramROMFirstBank { get; set; } = new Range(0x8000, 0xBFFF);

            public static Range ProgramROMUpperBank { get; set; } = new Range(0xC000, 0xFFFF);
            public static Range ProgramROMLastBank { get; set; } = new Range(0xC000, 0xFFFF);
        }

        protected readonly NESCartridge cartridge;

        public BaseMapper(string name, NESCartridge cartridge)
            : base(new Range(0x8000, 0xFFFF), $"{name} Mapper")
        {
            this.cartridge = cartridge;
        }

        /// <summary>
        /// Gets or sets a function returning the current CPU cycle, for mappers whose behavior depends on write timing.
        /// </summary>
        public System.Func<long>? CPUCycle { get; set; }

        /// <summary>
        /// Gets or sets a function returning the current PPU dot (counted since power-on), for mappers that time PPU events.
        /// </summary>
        public System.Func<long>? PPUDot { get; set; }

        /// <summary>
        /// Gets whether the cartridge is pulling the CPU's IRQ line low.
        /// </summary>
        public bool IRQLine { get; protected set; }

        /// <summary>
        /// Gets or sets a function returning the CPU data bus, for reads of addresses nothing drives (open bus).
        /// </summary>
        public System.Func<byte>? OpenBus { get; set; }

        /// <summary>
        /// Gets the value a read sees when the cartridge doesn't drive the data bus.
        /// </summary>
        protected byte ReadOpenBus() => this.OpenBus?.Invoke() ?? 0x00;

        /// <summary>
        /// Gets whether the mapper wants to hear about PPU address line A12 changes (see <see cref="OnPPUA12Changed"/>).
        /// </summary>
        public virtual bool WatchesPPUA12 => false;

        /// <summary>
        /// Called when PPU address line A12 changes, if <see cref="WatchesPPUA12"/>.
        /// </summary>
        /// <param name="isHigh">True if A12 went high.</param>
        public virtual void OnPPUA12Changed(bool isHigh)
        {
        }

        /// <summary>
        /// Gets whether the mapper wants the address of every PPU memory access as it is latched (see <see cref="OnPPUAddressLatched"/>).
        /// </summary>
        public virtual bool WatchesPPUAddressLatch => false;

        /// <summary>
        /// Called on the ALE dot of each PPU memory access with its address, if <see cref="WatchesPPUAddressLatch"/>.
        /// </summary>
        public virtual void OnPPUAddressLatched(int address)
        {
        }

        /// <summary>
        /// Gets or sets a function returning the dot (0-340) the PPU is on within its scanline.
        /// </summary>
        public System.Func<int>? PPUCycle { get; set; }

        /// <summary>
        /// Gets or sets a function returning the PPU's scanline (-1 for the pre-render line, 0-239 visible, 240-260 after).
        /// </summary>
        public System.Func<int>? PPUScanline { get; set; }

        /// <summary>
        /// Gets whether the mapper has registers in the expansion area at $4020-$5FFF, so CPU reads and writes there reach it.
        /// </summary>
        public virtual bool UsesExpansionArea => false;

        /// <summary>
        /// Gets whether the mapper is clocked every CPU cycle (see <see cref="OnCPUCycle"/>): cycle-counting IRQs and expansion audio.
        /// </summary>
        public virtual bool WatchesCPUCycles => false;

        /// <summary>
        /// Called at the end of every CPU cycle, if <see cref="WatchesCPUCycles"/>.
        /// </summary>
        public virtual void OnCPUCycle()
        {
        }

        /// <summary>
        /// Gets whether the mapper listens in on CPU writes to the PPU registers (see <see cref="OnPPURegisterWrite"/>).
        /// </summary>
        public virtual bool WatchesPPURegisterWrites => false;

        /// <summary>
        /// Called when the CPU writes a PPU register ($2000-$2007, mirrored), if <see cref="WatchesPPURegisterWrites"/>.
        /// </summary>
        /// <param name="register">The register, 0-7.</param>
        /// <param name="value">The value written.</param>
        public virtual void OnPPURegisterWrite(int register, byte value)
        {
        }

        /// <summary>
        /// Gets the cartridge's own sound chip, mixed in with the APU's output, or null if it has none.
        /// </summary>
        public virtual IExpansionAudio? ExpansionAudio => null;

        public override byte[] GetBytes() => new byte[] { 0x0 };
        public abstract void AddMemorySegment(IMemorySegment memorySegment);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int GetOffset(Range range, int index)
        {
            if (range.Min == 0)
            {
                return index;
            }

            return index - range.Min;
        }
    }
}
