using MICE.Common.Interfaces;
using MICE.Common.Misc;
using MICE.Common.SaveStates;
using MICE.Components.Memory;
using MICE.PPU.RicohRP2C02.Components;

namespace MICE.PPU.RicohRP2C02
{
    public interface IPPUMemoryMap : IMemoryMap
    {
        /// <summary>
        /// Gets or sets the read buffer that is buffered by certain PPU Reads/Writes.
        /// </summary>
        public byte ReadBuffer { get; set; }
    }

    /// <summary>
    /// A class that represents how the NES PPU's memory is mapped out.
    /// </summary>
    public class PPURawMemoryMap : MemoryMapper, IPPUMemoryMap
    {
        public PPURawMemoryMap() : base()
        {
            // http://nesdev.com/NESDoc.pdf - Figure 3-1 PPU memory map

            // Pattern Tables
            this.Add(new PatternTable(0x0000, 0x0FFF, "Pattern Table 0"));
            this.Add(new PatternTable(0x1000, 0x1FFF, "Pattern Table 1"));

            // Name Tables
            this.Add(new Nametable(0x2000, 0x23FF, "Name Table 0"));
            this.Add(new Nametable(0x2400, 0x27FF, "Name Table 1"));
            this.Add(new Nametable(0x2800, 0x2BFF, "Name Table 2"));
            this.Add(new Nametable(0x2C00, 0x2FFF, "Name Table 3"));

            this.Add(new MirroredMemory(0X3000, 0x3EFF, 0x2000, 0x2FFF, this, "Mirrored Name Tables"));

            // Palettes
            this.Add(new Palette(0x3F00, 0x3F03, "Background palette 0"));
            this.Add(new Palette(0x3F04, 0x3F07, "Background palette 1"));
            this.Add(new Palette(0x3F08, 0x3F0B, "Background palette 2"));
            this.Add(new Palette(0x3F0C, 0x3F0F, "Background palette 3"));

            this.Add(new MirroredMemory(0x3F10, 0x3F10, 0x3F00, 0x3F00, this, "Mirrored Universal background color byte"));
            this.Add(new MirroredMemory(0x3F14, 0x3F14, 0x3F04, 0x3F04, this, "Mirrored Background palette 0 byte"));
            this.Add(new MirroredMemory(0x3F18, 0x3F18, 0x3F08, 0x3F08, this, "Mirrored Background palette 1 byte"));
            this.Add(new MirroredMemory(0x3F1C, 0x3F1C, 0x3F0C, 0x3F0C, this, "Mirrored Background palette 2 byte"));

            this.Add(new Palette(0x3F11, 0x3F13, "Sprite palette 0"));
            this.Add(new Palette(0x3F15, 0x3F17, "Sprite palette 1"));
            this.Add(new Palette(0x3F19, 0x3F1B, "Sprite palette 2"));
            this.Add(new Palette(0x3F1D, 0x3F1F, "Sprite palette 3"));

            this.Add(new MirroredMemory(0x3F20, 0x3FFF, 0x3F00, 0x3F1F, this, "Mirrored Palettes"));

            // Mirrors
            this.Add(new MirroredMemory(0x4000, 0xFFFF, 0x0000, 0x3FFF, this, "Mirrored PPU"));

            this.patternTables = new[]
            {
                this.GetMemorySegment<PatternTable>("Pattern Table 0"),
                this.GetMemorySegment<PatternTable>("Pattern Table 1"),
            };

            this.nametables = new[]
            {
                this.GetMemorySegment<Nametable>("Name Table 0"),
                this.GetMemorySegment<Nametable>("Name Table 1"),
                this.GetMemorySegment<Nametable>("Name Table 2"),
                this.GetMemorySegment<Nametable>("Name Table 3"),
            };

            // Palette RAM is 32 bytes at $3F00, where $3F10/$3F14/$3F18/$3F1C mirror $3F00/$3F04/$3F08/$3F0C.
            this.palettes = new Palette[32];
            foreach (var palette in this.GetMemorySegments<Palette>())
            {
                for (int address = palette.Range.Min; address <= palette.Range.Max; address++)
                {
                    this.palettes[address & 0x1F] = palette;
                }
            }

            for (int i = 0x10; i < 0x20; i += 4)
            {
                this.palettes[i] = this.palettes[i - 0x10];
            }
        }

        private readonly PatternTable[] patternTables;
        private readonly Nametable[] nametables;
        private readonly Palette[] palettes;

        /// <summary>
        /// Gets or sets the read buffer that is buffered by certain PPU Reads/Writes.
        /// </summary>
        public byte ReadBuffer { get; set; }

        /// <summary>
        /// Gets the PPU address bus. The low 8 pins are shared with the data bus, so after a read they hold the value read.
        /// </summary>
        public ushort BusAddress { get; private set; }

        /// <summary>
        /// Gets the octal latch: the low byte of the address, latched on an ALE dot and used by the read dot after it.
        /// </summary>
        public byte OctalLatch { get; private set; }

        /// <summary>
        /// Gets the value of the last read done through the bus.
        /// </summary>
        public byte LastReadValue { get; private set; }

        /// <summary>
        /// Gets or sets a value indicating whether a read and an ALE happen on the same dot, which keeps the octal latch
        /// from taking the new address (the latch is in a feedback loop with the data bus).
        /// </summary>
        public bool IsLatchHeld { get; set; }

        /// <summary>
        /// First dot of a PPU memory access (ALE): the address goes on the bus and its low byte into the octal latch.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public void Latch(int address)
        {
            this.SetBusAddress(address & 0x3FFF);
            this.AddressLatched?.Invoke(address & 0x3FFF);
            if (!this.IsLatchHeld)
            {
                this.OctalLatch = (byte)address;
            }
        }

        /// <summary>
        /// Second dot of a PPU memory access: reads from the high bits of <paramref name="address"/> (which follow their
        /// source live) and the low byte held in the octal latch.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public byte ReadLatched(int address)
        {
            var busAddress = (address & 0x3F00) | this.OctalLatch;
            var value = this.ReadByte(busAddress);
            this.SetBusAddress((busAddress & 0x3F00) | value);
            this.LastReadValue = value;
            return value;
        }

        /// <summary>
        /// The dot 0 latch of the next pattern address: the bus and octal latch take the address, but the 1-dot pulse
        /// isn't reported as an A12 change (the MMC3's scanline counter is clocked by the pattern fetch on dot 5 instead,
        /// as blargg's mmc3_test 4-scanline_timing measured).
        /// </summary>
        public void LatchWithoutA12(int address)
        {
            this.BusAddress = (ushort)(address & 0x3FFF);
            if (!this.IsLatchHeld)
            {
                this.OctalLatch = (byte)address;
            }
        }

        /// <summary>
        /// Gets or sets what is told when PPU address line A12 changes (true: it went high). Cartridges such as MMC3
        /// watch A12 to count scanlines.
        /// </summary>
        public System.Action<bool>? A12Changed { get; set; }

        /// <summary>
        /// Gets or sets what is told the address of each PPU memory access on its ALE dot, when the address is latched.
        /// The MMC5 finds scanlines by watching these.
        /// </summary>
        public System.Action<int>? AddressLatched { get; set; }

        private int lastA12;

        /// <summary>
        /// Puts an address on the PPU address bus without a memory access: while the PPU isn't fetching, the bus shows v.
        /// </summary>
        public void SetIdleBusAddress(int address) => this.SetBusAddress(address & 0x3FFF);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void SetBusAddress(int address)
        {
            this.BusAddress = (ushort)address;

            if (((address ^ this.lastA12) & 0x1000) != 0)
            {
                this.OnA12Changed(address & 0x1000);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void OnA12Changed(int a12)
        {
            this.lastA12 = a12;
            this.A12Changed?.Invoke(a12 != 0);
        }
        /// <summary>
        /// Gets the palette RAM address ($3F00-$3F1F) an address in $3F00-$3FFF reads from, after mirroring.
        /// </summary>
        public static int GetPaletteAddress(int index)
        {
            index &= 0x1F;

            // Sprite palette entry 0 mirrors the matching background entry.
            if ((index & 0x13) == 0x10)
            {
                index &= 0x0F;
            }

            return 0x3F00 | index;
        }

        // Decodes PPU addresses directly instead of searching the memory segments for each byte.
        public override byte ReadByte(int index)
        {
            index &= 0x3FFF;

            if (index < 0x2000)
            {
                return this.patternTables[index >> 12].ReadByte(index);
            }

            if (index < 0x3F00)
            {
                // $3000-$3EFF mirrors $2000-$2EFF.
                index = 0x2000 | (index & 0x0FFF);
                return this.nametables[(index >> 10) & 0x03].ReadByte(index);
            }

            return this.ReadPalette(index);
        }

        /// <summary>
        /// Reads palette RAM ($3F00-$3FFF, with mirroring).
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public byte ReadPalette(int index)
        {
            index = GetPaletteAddress(index);
            var palette = this.palettes[index & 0x1F];
            return palette.Data[index - palette.Range.Min];
        }

        public override void Write(int index, byte value)
        {
            index &= 0x3FFF;

            if (index < 0x2000)
            {
                this.patternTables[index >> 12].Write(index, value);
            }
            else if (index < 0x3F00)
            {
                index = 0x2000 | (index & 0x0FFF);
                this.nametables[(index >> 10) & 0x03].Write(index, value);
            }
            else
            {
                index = GetPaletteAddress(index);
                var palette = this.palettes[index & 0x1F];
                palette.Data[index - palette.Range.Min] = value;
            }
        }

        public override ushort ReadShort(int index) => (ushort)(this.ReadByte(index + 1) << 8 | this.ReadByte(index));

        /// <summary>
        /// Writes palette RAM and the PPU bus's latches for a save state. Pattern tables and nametables belong to the
        /// cartridge's mapper, which saves them itself.
        /// </summary>
        public void SaveState(StateWriter writer)
        {
            writer.BeginSection("PPUMemoryMap");

            // The 28 distinct palette bytes ($3F10/$3F14/$3F18/$3F1C are mirrors).
            for (int i = 0; i < 0x20; i++)
            {
                if ((i & 0x13) != 0x10)
                {
                    writer.Write(this.ReadPalette(0x3F00 | i));
                }
            }

            writer.Write(this.ReadBuffer);
            writer.Write(this.BusAddress);
            writer.Write(this.OctalLatch);
            writer.Write(this.LastReadValue);
            writer.Write(this.IsLatchHeld);
            writer.Write(this.lastA12);
        }

        public void LoadState(ref StateReader reader)
        {
            reader.BeginSection("PPUMemoryMap");

            for (int i = 0; i < 0x20; i++)
            {
                if ((i & 0x13) != 0x10)
                {
                    var index = GetPaletteAddress(0x3F00 | i);
                    var palette = this.palettes[index & 0x1F];
                    palette.Data[index - palette.Range.Min] = reader.ReadByte();
                }
            }

            this.ReadBuffer = reader.ReadByte();
            this.BusAddress = reader.ReadUInt16();
            this.OctalLatch = reader.ReadByte();
            this.LastReadValue = reader.ReadByte();
            this.IsLatchHeld = reader.ReadBool();
            this.lastA12 = reader.ReadInt32();
        }
    }
}