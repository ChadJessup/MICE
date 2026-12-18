using MICE.PPU.RicohRP2C02.Components;
using System.Runtime.CompilerServices;

namespace MICE.PPU.RicohRP2C02.Handlers
{
    /// <summary>
    /// The PPU's sprite pipeline, dot by dot (https://www.nesdev.org/wiki/PPU_sprite_evaluation and PPU_rendering):
    /// - dots 1-64: secondary OAM is cleared to $FF;
    /// - dots 65-256: evaluation copies the sprites in range of this line (starting at OAMADDR, so a misaligned or non-zero
    ///   OAMADDR changes which sprite counts as "sprite zero") into secondary OAM, with the hardware's overflow search bug;
    /// - dots 257-320: the 8 sprites in secondary OAM are fetched into 8 output slots (X counter, attributes and two 8-bit
    ///   pattern shift registers), with garbage nametable fetches in between;
    /// - dots 1-256 of the next line: each slot's X counter counts down (even in forced blank), then its shift registers
    ///   output a pixel per dot (only while rendering). Dot 339 puts all slots back into "counting" mode while rendering.
    /// </summary>
    public class SpriteHandler
    {
        private static class Constants
        {
            public const int MaxSprites = 64;
            public const int MaxSpritesOnLine = 8;
        }

        private readonly PPURegisters registers;
        private readonly PPURawMemoryMap ppuMemoryMap;
        private readonly PaletteHandler paletteHandler;

        // Evaluation state.
        private int oamAddressHigh;
        private int oamAddressLow;
        private int oam2Address;
        private bool isOAM2Overflowed;
        private byte fetchY;
        private byte fetchTile;
        private byte fetchAttributes;
        private byte oamCopyBuffer;
        private bool isSpriteInRange;
        private bool isOAMCopyDone;
        private bool wasSpriteZeroAdded;
        private int overflowBugCounter;
        private bool isSpriteZeroInSlot0;

        // Output slots.
        private readonly byte[] slotPatternLow = new byte[Constants.MaxSpritesOnLine];
        private readonly byte[] slotPatternHigh = new byte[Constants.MaxSpritesOnLine];
        private readonly byte[] slotAttributes = new byte[Constants.MaxSpritesOnLine];
        private readonly byte[] slotCounter = new byte[Constants.MaxSpritesOnLine];
        private readonly bool[] slotCounting = new bool[Constants.MaxSpritesOnLine];

        // Slots with pattern data left are clocked every dot. The rest can't output anything, so they're only brought up
        // to date (their X counter and counting flag) when they're reloaded or at dot 339: see CatchUpSlot.
        private int busySlots;
        private long pixelClock;
        private readonly long[] slotIdleSince = new long[Constants.MaxSpritesOnLine];

        public SpriteHandler(
            IPPUMemoryMap ppuMemoryMap,
            PPURegisters registers,
            PaletteHandler paletteHandler)
        {
            this.registers = registers;
            this.ppuMemoryMap = (PPURawMemoryMap)ppuMemoryMap;
            this.paletteHandler = paletteHandler;
        }

        public bool IsSmallSprites
        {
            get => !this.registers.PPUCTRL.GetBit(5);
            set => this.registers.PPUCTRL.SetBit(5, !value);
        }

        public bool DrawLeft8SpritePixels
        {
            get => this.registers.PPUMASK.GetBit(2);
            set => this.registers.PPUMASK.SetBit(2, value);
        }

        public bool ShowSprites
        {
            get => this.registers.PPUMASK.GetBit(4);
            set => this.registers.PPUMASK.SetBit(4, value);
        }

        public bool IsSpritePatternTableAddress1000
        {
            get => this.registers.PPUCTRL.GetBit(3);
            set => this.registers.PPUCTRL.SetBit(3, value);
        }

        /// <summary>
        /// Gets or sets a value indicating if there was sprite overflow (more than 8 sprites on scanline).
        /// </summary>
        public bool WasSpriteOverflow
        {
            get => this.registers.PPUSTATUS.GetBit(5);
            set => this.registers.PPUSTATUS.SetBit(5, value);
        }

        /// <summary>
        /// Gets or sets a value when Sprite 0 was hit.
        /// </summary>
        public bool WasSprite0Hit
        {
            get => this.registers.PPUSTATUS.GetBit(6);
            set => this.registers.PPUSTATUS.SetBit(6, value);
        }

        /// <summary>
        /// One dot of secondary OAM clearing and sprite evaluation (dots 1-256 of a visible line, while rendering).
        /// </summary>
        public void Evaluate(OAM primaryOAM, OAM secondaryOAM, int scanline, int cycle)
        {
            if (cycle <= 64)
            {
                // Clear secondary OAM, one byte every 2 dots.
                this.oamCopyBuffer = 0xFF;
                secondaryOAM[(cycle - 1) >> 1] = 0xFF;
                if (cycle == 63)
                {
                    this.isOAM2Overflowed = false;
                }

                return;
            }

            if (cycle == 65)
            {
                var oamAddress = this.registers.OAMADDR.ReadInternal();
                this.oamAddressHigh = (oamAddress >> 2) & 0x3F;
                this.oamAddressLow = oamAddress & 0x03;
                this.oam2Address = 0;
                this.isOAM2Overflowed = false;
                this.isSpriteInRange = false;
                this.isOAMCopyDone = false;
                this.wasSpriteZeroAdded = false;
                this.overflowBugCounter = 0;
            }

            if ((cycle & 1) == 1)
            {
                // Odd dots read primary OAM.
                this.oamCopyBuffer = primaryOAM[(this.oamAddressHigh << 2) | (this.oamAddressLow & 0x03)];
            }
            else
            {
                // Even dots write secondary OAM (or, once it's full, read it instead).
                this.EvaluateWrite(secondaryOAM, scanline, cycle);
                this.registers.OAMADDR.WriteInternal((byte)((this.oamAddressHigh << 2) | (this.oamAddressLow & 0x03)));
            }

            if (cycle == 255)
            {
                this.isOAM2Overflowed = false;
            }
            else if (cycle == 256)
            {
                this.isSpriteZeroInSlot0 = this.wasSpriteZeroAdded;
            }
        }

        private void EvaluateWrite(OAM secondaryOAM, int scanline, int cycle)
        {
            if (this.isOAMCopyDone)
            {
                this.oamAddressHigh = (this.oamAddressHigh + 1) & 0x3F;
                if (this.isOAM2Overflowed)
                {
                    this.oamCopyBuffer = secondaryOAM[this.oam2Address];
                }

                return;
            }

            var height = this.IsSmallSprites ? 8 : 16;
            if (!this.isSpriteInRange && scanline >= this.oamCopyBuffer && scanline < this.oamCopyBuffer + height)
            {
                this.isSpriteInRange = true;

                // Whatever is in range on dot 66 is treated as sprite zero, wherever OAMADDR started.
                if (cycle == 66)
                {
                    this.wasSpriteZeroAdded = true;
                }
            }

            if (!this.isOAM2Overflowed)
            {
                secondaryOAM[this.oam2Address] = this.oamCopyBuffer;

                if (this.isSpriteInRange)
                {
                    // Copying moves OAMADDR on by 1 (with carry), so a misaligned address stays misaligned. The range
                    // comparator still runs on the X byte; if X isn't "in range" the address is also ANDed with $FC.
                    var isXByte = (this.oam2Address & 0x03) == 0x03;
                    var isXInRange = scanline >= this.oamCopyBuffer && scanline < this.oamCopyBuffer + height;
                    this.IncrementOAM2Address();
                    if (++this.oamAddressLow == 4)
                    {
                        this.oamAddressLow = 0;
                        this.oamAddressHigh = (this.oamAddressHigh + 1) & 0x3F;
                        if (this.oamAddressHigh == 0)
                        {
                            this.isOAMCopyDone = true;
                        }
                    }

                    if (isXByte && !isXInRange)
                    {
                        this.oamAddressLow = 0;
                    }

                    if ((this.oam2Address & 0x03) == 0)
                    {
                        // All 4 bytes copied.
                        this.isSpriteInRange = false;
                    }
                }
                else
                {
                    // Not in range: next sprite, realigned (OAMADDR + 4, AND $FC).
                    this.oamAddressHigh = (this.oamAddressHigh + 1) & 0x3F;
                    this.oamAddressLow = 0;
                    if (this.oamAddressHigh == 0)
                    {
                        this.isOAMCopyDone = true;
                    }
                }
            }
            else
            {
                // Secondary OAM is full: the overflow search, with its bug.
                this.oamCopyBuffer = secondaryOAM[this.oam2Address];

                if (this.isSpriteInRange)
                {
                    this.WasSpriteOverflow = true;

                    this.oamAddressLow++;
                    if (this.oamAddressLow == 4)
                    {
                        this.oamAddressHigh = (this.oamAddressHigh + 1) & 0x3F;
                        this.oamAddressLow = 0;
                    }

                    // It reads the rest of that "sprite", then stops searching.
                    if (this.overflowBugCounter == 0)
                    {
                        this.overflowBugCounter = 3;
                    }
                    else if (--this.overflowBugCounter == 0)
                    {
                        this.isOAMCopyDone = true;
                        this.oamAddressLow = 0;
                    }
                }
                else
                {
                    // The bug: n and m both increment (without carry), so OAMADDR goes up by 5.
                    this.oamAddressHigh = (this.oamAddressHigh + 1) & 0x3F;
                    this.oamAddressLow = (this.oamAddressLow + 1) & 0x03;
                    if (this.oamAddressHigh == 0)
                    {
                        this.isOAMCopyDone = true;
                    }
                }
            }
        }

        /// <summary>
        /// Moves the OAM2 address on. Once it wraps past the last byte the "OAM2 overflowed" flag freezes it at 0, until
        /// rendering clears the flag on dot 63, 255 or 339.
        /// </summary>
        private void IncrementOAM2Address()
        {
            if (this.isOAM2Overflowed)
            {
                return;
            }

            this.oam2Address = (this.oam2Address + 1) & 0x1F;
            if (this.oam2Address == 0)
            {
                this.isOAM2Overflowed = true;
            }
        }

        /// <summary>
        /// One dot of sprite fetching (dots 257-320 while rendering). Each 8-dot slot reads Y, tile and attributes from OAM2,
        /// then reads X for 4 dots while the pattern is fetched; the OAM2 address moves on after each byte except the
        /// first 3 reads of X.
        /// </summary>
        public void FetchStep(OAM secondaryOAM, int scanline, int cycle)
        {
            if (cycle == 257)
            {
                this.oam2Address = 0;
            }

            var step = (cycle - 257) & 0x07;
            this.oamCopyBuffer = secondaryOAM[this.oam2Address];

            switch (step)
            {
                case 0:
                    this.fetchY = this.oamCopyBuffer;
                    break;
                case 1:
                    this.fetchTile = this.oamCopyBuffer;
                    break;
                case 2:
                    this.fetchAttributes = this.oamCopyBuffer;
                    break;
                case 3:
                    this.LoadSlot(scanline, (cycle - 257) >> 3, this.fetchY, this.fetchTile, this.fetchAttributes, this.oamCopyBuffer);
                    break;
            }

            if (step < 3 || step == 7)
            {
                this.IncrementOAM2Address();
            }
        }

        /// <summary>
        /// Dots 321-340 while rendering: OAM2 is read at its current address (normally 0); dot 339 clears the
        /// "OAM2 overflowed" flag.
        /// </summary>
        public void IdleStep(OAM secondaryOAM, int cycle)
        {
            this.oamCopyBuffer = secondaryOAM[this.oam2Address];
            if (cycle == 339)
            {
                this.isOAM2Overflowed = false;
            }
        }

        /// <summary>
        /// Loads output slot <paramref name="slot"/> and fetches its pattern.
        /// </summary>
        private void LoadSlot(int scanline, int slot, byte spriteY, byte tile, byte attributes, byte spriteX)
        {
            // The range check is redone here. The pre-render line counts as line 261 & 255 = 5, so stale secondary OAM
            // (from line 239, or from before rendering was disabled) can put a sprite on line 0.
            var height = this.IsSmallSprites ? 8 : 16;
            var row = (scanline < 0 ? 261 & 0xFF : scanline) - spriteY;
            var isInRange = row >= 0 && row < height;

            if (!isInRange)
            {
                // Unused slots fetch tile $FF and stay transparent.
                tile = 0xFF;
                row = 0;
                attributes = 0;
            }
            else if ((attributes & 0x80) != 0)
            {
                row = height - 1 - row;
            }

            int address;
            if (height == 8)
            {
                address = (this.IsSpritePatternTableAddress1000 ? 0x1000 : 0x0000) + (tile * 16) + row;
            }
            else
            {
                address = ((tile & 0x01) * 0x1000) + ((tile & 0xFE) * 16) + (row < 8 ? row : 16 + row - 8);
            }

            var low = this.ppuMemoryMap.ReadByte(address);
            var high = this.ppuMemoryMap.ReadByte(address + 8);

            if (!isInRange)
            {
                low = 0;
                high = 0;
            }
            else if ((attributes & 0x40) != 0)
            {
                low = ReverseBits(low);
                high = ReverseBits(high);
            }

            this.CatchUpSlot(slot);
            this.slotPatternLow[slot] = low;
            this.slotPatternHigh[slot] = high;
            this.slotAttributes[slot] = attributes;
            this.slotCounter[slot] = spriteX;
            if ((low | high) != 0)
            {
                this.busySlots |= 1 << slot;
            }
            else
            {
                this.busySlots &= ~(1 << slot);
                this.slotIdleSince[slot] = this.pixelClock;
            }
        }

        /// <summary>
        /// Dot 339 while rendering: every slot goes back to counting down its X position.
        /// </summary>
        public void StartCounting()
        {
            for (int i = 0; i < Constants.MaxSpritesOnLine; i++)
            {
                this.CatchUpSlot(i);
                this.slotCounting[i] = true;
            }
        }

        /// <summary>
        /// Applies the dots an idle slot (no pattern data left) wasn't clocked for: its X counter counts down, then it
        /// stops counting.
        /// </summary>
        private void CatchUpSlot(int slot)
        {
            if ((this.busySlots & (1 << slot)) != 0)
            {
                return;
            }

            var clocks = this.pixelClock - this.slotIdleSince[slot];
            this.slotIdleSince[slot] = this.pixelClock;
            if (clocks == 0 || !this.slotCounting[slot])
            {
                return;
            }

            if (clocks <= this.slotCounter[slot])
            {
                this.slotCounter[slot] -= (byte)clocks;
            }
            else
            {
                this.slotCounter[slot] = 0;
                this.slotCounting[slot] = false;
            }
        }

        /// <summary>
        /// Clocks the slots for one visible dot and returns the front-most opaque sprite pixel.
        /// </summary>
        /// <param name="isRendering">Whether rendering is enabled; the shift registers only shift then.</param>
        /// <param name="colorIndex">The sprite pixel as a palette index ($10 + palette * 4 + color), 0 if none.</param>
        /// <param name="isBehindBackground">Whether that sprite is behind the background.</param>
        /// <param name="isSpriteZero">Whether slot 0 holds sprite zero and has an opaque pixel here.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ClockPixel(bool isRendering, out byte colorIndex, out bool isBehindBackground, out bool isSpriteZero)
        {
            colorIndex = 0;
            isBehindBackground = false;
            isSpriteZero = false;
            this.pixelClock++;

            for (int busy = this.busySlots; busy != 0; busy &= busy - 1)
            {
                var i = System.Numerics.BitOperations.TrailingZeroCount(busy);
                if (this.slotCounting[i])
                {
                    if (this.slotCounter[i] != 0)
                    {
                        // X counters keep counting even during forced blank.
                        this.slotCounter[i]--;
                        continue;
                    }

                    this.slotCounting[i] = false;
                }

                if (!isRendering)
                {
                    continue;
                }

                var low = this.slotPatternLow[i];
                var high = this.slotPatternHigh[i];
                var color = ((low >> 7) & 1) | (((high >> 7) & 1) << 1);
                this.slotPatternLow[i] = (byte)(low << 1);
                this.slotPatternHigh[i] = (byte)(high << 1);
                if (((low | high) & 0x7F) == 0)
                {
                    // Nothing left to draw: idle from the next dot.
                    this.busySlots &= ~(1 << i);
                    this.slotIdleSince[i] = this.pixelClock;
                }

                if (color != 0 && colorIndex == 0)
                {
                    var attributes = this.slotAttributes[i];
                    colorIndex = (byte)(0x10 | ((attributes & 0x03) << 2) | color);
                    isBehindBackground = (attributes & 0x20) != 0;
                }

                if (i == 0 && color != 0 && this.isSpriteZeroInSlot0)
                {
                    isSpriteZero = true;
                }
            }
        }

        /// <summary>
        /// Gets the value a $2004 read sees while sprite evaluation runs.
        /// </summary>
        public byte OAMCopyBuffer => this.oamCopyBuffer;

        public void ClearSprites()
        {
            this.isSpriteZeroInSlot0 = false;
        }

        private static byte ReverseBits(byte value)
        {
            value = (byte)(((value & 0xF0) >> 4) | ((value & 0x0F) << 4));
            value = (byte)(((value & 0xCC) >> 2) | ((value & 0x33) << 2));
            return (byte)(((value & 0xAA) >> 1) | ((value & 0x55) << 1));
        }
    }
}
