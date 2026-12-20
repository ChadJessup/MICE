using MICE.Common.SaveStates;
using MICE.PPU.RicohRP2C02.Components;
using System.Runtime.CompilerServices;

namespace MICE.PPU.RicohRP2C02.Handlers
{
    /// <summary>
    /// The PPU's background pipeline, dot by dot (https://www.nesdev.org/wiki/PPU_rendering):
    /// every 8 dots it fetches a nametable byte, an attribute byte and the two pattern bytes of the next tile, and two
    /// 16-bit pattern shift registers plus two 8-bit attribute shift registers (fed from a 2-bit latch) produce one pixel
    /// per dot. The shift registers only move while rendering is enabled, so they go stale during H-blank and forced blank.
    /// </summary>
    public class BackgroundHandler
    {
        private readonly PPUInternalRegisters internalRegisters;
        private readonly PaletteHandler paletteHandler;
        private readonly ScrollHandler scrollHandler;
        private readonly PPURawMemoryMap ppuMemoryMap;
        private readonly PPURegisters registers;

        // The tile being fetched.
        private byte nameTableByte;
        private byte attributeBits;
        private byte lowTileByte;
        private byte highTileByte;

        // The shift registers. Shifting brings a 0 into the low plane and a 1 into the high plane (the serial inputs).
        private ushort patternLow;
        private ushort patternHigh;
        private byte attributeLow;
        private byte attributeHigh;
        private bool attributeLatchLow;
        private bool attributeLatchHigh;

        // Which tile the shift registers' two bytes came from, and the shifts since the last reload, so the tile under
        // the pixel being drawn is known (for the background tile map; not part of the PPU's real state).
        private byte tileInHighByte;
        private byte tileInLowByte;
        private int shiftsSinceReload;

        public BackgroundHandler(
            IPPUMemoryMap ppuMemoryMap,
            PPURegisters registers,
            PPUInternalRegisters internalRegisters,
            ScrollHandler scrollHandler,
            PaletteHandler paletteHandler)
        {
            this.registers = registers;
            this.ppuMemoryMap = (PPURawMemoryMap)ppuMemoryMap;
            this.scrollHandler = scrollHandler;
            this.paletteHandler = paletteHandler;
            this.internalRegisters = internalRegisters;
        }

        public void SaveState(StateWriter writer)
        {
            writer.BeginSection("PPUBackground");
            writer.Write(this.nameTableByte);
            writer.Write(this.attributeBits);
            writer.Write(this.lowTileByte);
            writer.Write(this.highTileByte);
            writer.Write(this.patternLow);
            writer.Write(this.patternHigh);
            writer.Write(this.attributeLow);
            writer.Write(this.attributeHigh);
            writer.Write(this.attributeLatchLow);
            writer.Write(this.attributeLatchHigh);
        }

        public void LoadState(ref StateReader reader)
        {
            reader.BeginSection("PPUBackground");
            this.nameTableByte = reader.ReadByte();
            this.attributeBits = reader.ReadByte();
            this.lowTileByte = reader.ReadByte();
            this.highTileByte = reader.ReadByte();
            this.patternLow = reader.ReadUInt16();
            this.patternHigh = reader.ReadUInt16();
            this.attributeLow = reader.ReadByte();
            this.attributeHigh = reader.ReadByte();
            this.attributeLatchLow = reader.ReadBool();
            this.attributeLatchHigh = reader.ReadBool();
        }

        public int BaseNametableAddress => (this.registers.PPUCTRL.GetBit(0) ? 1 : 0) | (this.registers.PPUCTRL.GetBit(1) ? 1 : 0) << 2;

        public bool DrawLeft8BackgroundPixels
        {
            get => this.registers.PPUMASK.GetBit(1);
            set => this.registers.PPUMASK.SetBit(1, value);
        }

        public bool ShowBackground
        {
            get => this.registers.PPUMASK.GetBit(3);
            set => this.registers.PPUMASK.SetBit(3, value);
        }

        public bool IsBackgroundPatternTableAddress1000
        {
            get => this.registers.PPUCTRL.GetBit(4);
            set => this.registers.PPUCTRL.SetBit(4, value);
        }

        /// <summary>
        /// Gets the last value read from PPU memory (what a $2007 read on the same dot picks up).
        /// </summary>
        public byte LastFetchedValue => this.ppuMemoryMap.LastReadValue;

        /// <summary>
        /// Address of the nametable byte for the tile v points at.
        /// </summary>
        public ushort NametableAddress => (ushort)(0x2000 | (this.internalRegisters.v & 0x0FFF));

        /// <summary>
        /// Address of the attribute byte for the tile v points at.
        /// </summary>
        public ushort AttributeAddress
        {
            get
            {
                var v = this.internalRegisters.v;
                return (ushort)(0x23C0 | (v & 0x0C00) | ((v >> 4) & 0x38) | ((v >> 2) & 0x07));
            }
        }

        /// <summary>
        /// One dot of the fetch cadence (dots 1-256 and 321-336). Each fetch takes 2 dots: the address is latched on the
        /// odd dot (ALE) and read on the even dot, from the address's current high bits and the latched low byte.
        /// Nametable on dots 1-2 of each 8, attribute on 3-4, pattern low on 5-6 and pattern high on 7-8.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Fetch(int cycle)
        {
            var memory = this.ppuMemoryMap;
            switch (cycle & 0x07)
            {
                case 1:
                    memory.Latch(this.NametableAddress);
                    break;
                case 2:
                    this.nameTableByte = memory.ReadLatched(this.NametableAddress);
                    break;
                case 3:
                    memory.Latch(this.AttributeAddress);
                    break;
                case 4:
                    {
                        var v = this.internalRegisters.v;
                        var shift = ((v >> 4) & 0x04) | (v & 0x02);
                        this.attributeBits = (byte)((memory.ReadLatched(this.AttributeAddress) >> shift) & 0x03);
                        break;
                    }

                case 5:
                    memory.Latch(this.PatternAddress);
                    break;
                case 6:
                    this.lowTileByte = memory.ReadLatched(this.PatternAddress);
                    break;
                case 7:
                    memory.Latch(this.PatternAddress + 8);
                    break;
                case 0:
                    this.highTileByte = memory.ReadLatched(this.PatternAddress + 8);
                    break;
            }
        }

        private int PatternAddress
            => (this.IsBackgroundPatternTableAddress1000 ? 0x1000 : 0x0000) + (this.nameTableByte * 16) + this.scrollHandler.vFineYScroll;

        /// <summary>
        /// Dot 0: the bus latches the pattern address register's address.
        /// </summary>
        public void LatchPatternAddress() => this.ppuMemoryMap.LatchWithoutA12(this.PatternAddress);

        /// <summary>
        /// A dummy nametable fetch over 2 dots (garbage fetches during sprite loading, and dots 337-340).
        /// </summary>
        public void DummyNametableFetch(bool isLatchDot)
        {
            if (isLatchDot)
            {
                this.ppuMemoryMap.Latch(this.NametableAddress);
            }
            else
            {
                this.ppuMemoryMap.ReadLatched(this.NametableAddress);
            }
        }

        /// <summary>
        /// A dummy attribute fetch over 2 dots (garbage fetches during sprite loading).
        /// </summary>
        public void DummyAttributeFetch(bool isLatchDot)
        {
            if (isLatchDot)
            {
                this.ppuMemoryMap.Latch(this.AttributeAddress);
            }
            else
            {
                this.ppuMemoryMap.ReadLatched(this.AttributeAddress);
            }
        }
        /// <summary>
        /// Shifts the shift registers by one (dots 2-257 and 322-337 while rendering).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Shift()
        {
            this.patternLow = (ushort)(this.patternLow << 1);
            this.patternHigh = (ushort)((this.patternHigh << 1) | 1);
            this.attributeLow = (byte)((this.attributeLow << 1) | (this.attributeLatchLow ? 1 : 0));
            this.attributeHigh = (byte)((this.attributeHigh << 1) | (this.attributeLatchHigh ? 1 : 0));
            this.shiftsSinceReload++;
        }

        /// <summary>
        /// Loads the fetched tile into the low half of the shift registers (dots 9, 17, ... 257, 329 and 337).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Reload()
        {
            this.patternLow = (ushort)((this.patternLow & 0xFF00) | this.lowTileByte);
            this.patternHigh = (ushort)((this.patternHigh & 0xFF00) | this.highTileByte);
            this.attributeLatchLow = (this.attributeBits & 0x01) != 0;
            this.attributeLatchHigh = (this.attributeBits & 0x02) != 0;
            this.tileInHighByte = this.tileInLowByte;
            this.tileInLowByte = this.nameTableByte;
            this.shiftsSinceReload = 0;
        }

        /// <summary>
        /// Gets the nametable tile number of the background pixel at the current dot (the tile it is drawn from).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte GetPixelTile()
            => this.scrollHandler.FineXScroll + this.shiftsSinceReload < 8 ? this.tileInHighByte : this.tileInLowByte;

        /// <summary>
        /// Gets the background palette (0-3, from the attribute table) of the tile at the current dot, whether or not this
        /// pixel is transparent.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte GetPixelPalette()
        {
            var attributeBit = 7 - this.scrollHandler.FineXScroll;
            return (byte)(((this.attributeLow >> attributeBit) & 1) | (((this.attributeHigh >> attributeBit) & 1) << 1));
        }

        /// <summary>
        /// Gets the background pixel at the current dot as a 4-bit palette index (palette * 4 + color), 0 if transparent.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte GetPixelIndex()
        {
            var fineX = this.scrollHandler.FineXScroll;
            var bit = 15 - fineX;
            var color = ((this.patternLow >> bit) & 1) | (((this.patternHigh >> bit) & 1) << 1);
            if (color == 0)
            {
                return 0;
            }

            var attributeBit = 7 - fineX;
            var palette = ((this.attributeLow >> attributeBit) & 1) | (((this.attributeHigh >> attributeBit) & 1) << 1);

            return (byte)((palette << 2) | color);
        }
    }
}
