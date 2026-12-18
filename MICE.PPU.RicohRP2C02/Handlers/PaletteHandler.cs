using MICE.Common.Interfaces;
using MICE.PPU.RicohRP2C02.Components;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace MICE.PPU.RicohRP2C02.Handlers
{
    public class PaletteHandler
    {
        private List<IMemorySegment> palettes = new List<IMemorySegment>();
        private Palette backgroundPalette0;
        private Palette backgroundPalette1;
        private Palette backgroundPalette2;
        private Palette backgroundPalette3;

        private Palette spritePalette0;
        private Palette spritePalette1;
        private Palette spritePalette2;
        private Palette spritePalette3;

        private readonly PPURawMemoryMap memoryMap;

        public PaletteHandler(IPPUMemoryMap memoryMap)
        {
            this.memoryMap = (PPURawMemoryMap)memoryMap;

            var memorySegments = this.memoryMap.GetSegmentsInRange(0x3F00, 0x3FFF);

            this.backgroundPalette0 = this.memoryMap.GetMemorySegment<Palette>("Background palette 0");
            this.backgroundPalette1 = this.memoryMap.GetMemorySegment<Palette>("Background palette 1");
            this.backgroundPalette2 = this.memoryMap.GetMemorySegment<Palette>("Background palette 2");
            this.backgroundPalette3 = this.memoryMap.GetMemorySegment<Palette>("Background palette 3");

            this.spritePalette0 = this.memoryMap.GetMemorySegment<Palette>("Sprite palette 0");
            this.spritePalette1 = this.memoryMap.GetMemorySegment<Palette>("Sprite palette 1");
            this.spritePalette2 = this.memoryMap.GetMemorySegment<Palette>("Sprite palette 2");
            this.spritePalette3 = this.memoryMap.GetMemorySegment<Palette>("Sprite palette 3");
        }

        public byte UniversalBackgroundColor => this.backgroundPalette0.GetColor(0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte GetBackgroundColor(int paletteId, byte colorIndex)
        {
            // Rendering reads palette RAM directly: it must not touch the $2007 read buffer.
            return colorIndex == 0
             ? this.UniversalBackgroundColor
             : this.GetColorFromAddress((ushort)(0x3f00 + 4 * paletteId + colorIndex));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte GetSpriteColor(Sprite sprite)
        {
            sprite.PaletteAddress = (ushort)(0x3f10 + 4 * sprite.PaletteNumber + sprite.ColorIndex);

            return sprite.ColorIndex == 0
             ? this.UniversalBackgroundColor
             : this.GetColorFromAddress(sprite.PaletteAddress);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte GetColorFromAddress(ushort address) => this.memoryMap.ReadPalette(address);
    }
}
