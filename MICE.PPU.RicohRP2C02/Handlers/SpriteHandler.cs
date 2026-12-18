using MICE.Common.Interfaces;
using MICE.PPU.RicohRP2C02.Components;
using System.Collections.Generic;

namespace MICE.PPU.RicohRP2C02.Handlers
{
    public class SpriteHandler
    {
        private static class Constants
        {
            public const int MaxSprites = 64;
            public const int MaxSpritesOnLine = 8;
        }

        private readonly PPURegisters registers;
        private readonly IMemoryMap ppuMemoryMap;
        private readonly PaletteHandler paletteHandler;
        private readonly List<Sprite> currentSprites = new List<Sprite>(Constants.MaxSprites);

        // Up to 8 sprites per scanline, reused every line instead of allocating new ones.
        private readonly Sprite[] currentScanlineSprites = new Sprite[Constants.MaxSpritesOnLine];
        private int currentScanlineSpriteCount;

        public SpriteHandler(
            IPPUMemoryMap ppuMemoryMap,
            PPURegisters registers,
            PaletteHandler paletteHandler)
        {
            this.registers = registers;
            this.ppuMemoryMap = ppuMemoryMap;
            this.paletteHandler = paletteHandler;

            for (int i = 0; i < this.currentScanlineSprites.Length; i++)
            {
                this.currentScanlineSprites[i] = new Sprite();
            }
        }

        public int CurrentScanlineSpriteCount => this.currentScanlineSpriteCount;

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
        /// Note, there was a hardware bug on this, so behavior might be difficult to follow once fully implemented.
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
        /// Finds the sprites to draw on the next scanline. Called at the end of <paramref name="scanline"/>, so a sprite
        /// whose OAM Y is <paramref name="scanline"/> appears from the following line on, as on the NES.
        /// </summary>
        public void EvaluateSpritesOnScanline(OAM oam, int scanline, int cycle)
        {
            this.currentScanlineSpriteCount = 0;

            var isSmallSprites = this.IsSmallSprites;
            var isPattern1000 = this.IsSpritePatternTableAddress1000;
            var spriteHeight = isSmallSprites ? 8 : 16;

            for (byte index = 0; index < Constants.MaxSprites; index++)
            {
                var spriteY = oam[index * 4];
                var spriteRow = scanline - spriteY;

                if (spriteRow < 0 || spriteRow >= spriteHeight)
                {
                    continue;
                }

                // Only 8 sprites fit on a line. (The overflow flag is driven by StepOverflowEvaluation.)
                if (this.currentScanlineSpriteCount == Constants.MaxSpritesOnLine)
                {
                    break;
                }

                var sprite = this.currentScanlineSprites[this.currentScanlineSpriteCount++];
                sprite.Load(index, isSmallSprites, isPattern1000, oam);
                sprite.GatherPattern(spriteRow, this.ppuMemoryMap);
            }
        }

        // Sprite overflow flag timing (https://www.nesdev.org/wiki/PPU_sprite_evaluation). During dots 65-256 the PPU
        // reads primary OAM on odd dots: each sprite's Y (one read), plus 3 more reads to copy a sprite that's in range.
        // Once 8 sprites are found it keeps searching, but buggily: it increments the byte index m along with the sprite
        // index n, so it compares tile, attribute and X bytes as if they were Y. The flag is set on the dot it finds a match.
        private int overflowN;
        private int overflowM;
        private int overflowFound;
        private int overflowCopyReads;
        private bool isOverflowSearchDone;

        /// <summary>
        /// Starts sprite evaluation at dot 65 of a visible scanline.
        /// </summary>
        public void StartOverflowEvaluation()
        {
            this.overflowN = 0;
            this.overflowM = 0;
            this.overflowFound = 0;
            this.overflowCopyReads = 0;
            this.isOverflowSearchDone = false;
        }

        /// <summary>
        /// One OAM read of sprite evaluation (called on odd dots 65-255 while rendering).
        /// </summary>
        public void StepOverflowEvaluation(OAM oam, int scanline)
        {
            if (this.isOverflowSearchDone)
            {
                return;
            }

            // Still copying the 3 remaining bytes of an in-range sprite.
            if (this.overflowCopyReads > 0)
            {
                this.overflowCopyReads--;
                return;
            }

            var spriteHeight = this.IsSmallSprites ? 8 : 16;

            if (this.overflowFound < Constants.MaxSpritesOnLine)
            {
                var row = scanline - oam[this.overflowN * 4];
                if (row >= 0 && row < spriteHeight)
                {
                    this.overflowFound++;
                    this.overflowCopyReads = 3;
                }
            }
            else
            {
                var row = scanline - oam[(this.overflowN * 4) + this.overflowM];
                if (row >= 0 && row < spriteHeight)
                {
                    this.WasSpriteOverflow = true;
                    this.isOverflowSearchDone = true;
                    return;
                }

                // The hardware bug: m increments too (without carry into n).
                this.overflowM = (this.overflowM + 1) & 0x03;
            }

            if (++this.overflowN == Constants.MaxSprites)
            {
                this.isOverflowSearchDone = true;
            }
        }

        public (byte, Sprite) GetSpritePixel(int x, int y, OAM primaryOAM)
        {
            if (x <= 7 && !this.DrawLeft8SpritePixels)
            {
                return (0, null);
            }

            for (int index = 0; index < this.CurrentScanlineSpriteCount; ++index)
            {
                var sprite = this.currentScanlineSprites[index];

                if (!sprite.IsVisible(x))
                {
                    continue;
                }

                sprite.SetFinalPixel(this.ppuMemoryMap, x, y);

                if (sprite.IsTransparentPixel)
                {
                    continue;
                }

                var finalPixel = this.paletteHandler.GetSpriteColor(sprite);
                return (finalPixel, sprite);
            }

            return (0, null);
        }

        public (byte, Sprite) GetSpritePixel2(int x, int y, OAM primaryOAM)
        {
            if (x <= 8 && !this.DrawLeft8SpritePixels)
            {
                return (0, null);
            }

            for (int index = 0; index < this.CurrentScanlineSpriteCount; ++index)
            {
                var sprite = this.currentScanlineSprites[index];

                if (!sprite.IsVisible(x))
                {
                    continue;
                }

                sprite.SetFinalPixel(this.ppuMemoryMap, x, y);

                var finalPixel = this.paletteHandler.GetSpriteColor(sprite);
                return (finalPixel, sprite);
            }

            return (0, null);
        }

        public void ClearSprites()
        {
            this.currentScanlineSpriteCount = 0;
            this.currentSprites.Clear();
        }

        public void EvaluateSpritesOnScanline2(OAM primaryOAM, OAM secondaryOAM, int scanLine)
        {
            // Following steps and naming at: http://wiki.nesdev.com/w/index.php/PPU_sprite_evaluation
            // Most OAM reads are OAM[4 * n + m]
            // n = Sprite (0-63)
            // m = Byte of sprite (0-3)
            var n = 0;
            var m = 0;

            var secondaryOAMIndex = 0;
            var foundSprites = 0;

            var spriteHeight = this.IsSmallSprites ? 8 : 16;

            for (; n < Constants.MaxSprites && foundSprites < 8; n++, m = 0)
            {
                byte spriteY = primaryOAM[4 * n + m++];

                if (foundSprites <= 8)
                {
                    // I think NESDev is wrong here?...would cause issues. 0 in-range sprites would take up
                    // entire secondary OAM twice-over, methinks?
                    // secondaryOAM[secondaryOAMIndex++] = spriteY;
                }

                int spriteRow = scanLine - spriteY;

                if (spriteRow < 0 || spriteRow >= spriteHeight)
                {
                    continue;
                }

                foundSprites++;
                if (foundSprites <= 8)
                {
                    secondaryOAM[secondaryOAMIndex++] = spriteY;
                    secondaryOAM[secondaryOAMIndex++] = primaryOAM[4 * n + m++];
                    secondaryOAM[secondaryOAMIndex++] = primaryOAM[4 * n + m++];
                    secondaryOAM[secondaryOAMIndex++] = primaryOAM[4 * n + m++];
                }
            }
        }
    }
}