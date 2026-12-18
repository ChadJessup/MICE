using System;

namespace MICE.Nintendo.Hosting
{
    /// <summary>
    /// The NES's 64 colors as 32-bit ARGB (0xAARRGGBB), for turning the PPU's palette indices into pixels.
    /// </summary>
    public static class NESPalette
    {
        public static uint[] Argb { get; } =
        {
            0xFF545454, 0xFF001E74, 0xFF081090, 0xFF300088, 0xFF440064, 0xFF5C0030, 0xFF540400, 0xFF3C1800,
            0xFF202A00, 0xFF083A00, 0xFF004000, 0xFF003C00, 0xFF00323C, 0xFF000000, 0xFF000000, 0xFF000000,
            0xFF989698, 0xFF084CC4, 0xFF3032EC, 0xFF5C1EE4, 0xFF8814B0, 0xFFA01464, 0xFF982220, 0xFF783C00,
            0xFF545A00, 0xFF287200, 0xFF087C00, 0xFF007628, 0xFF006678, 0xFF000000, 0xFF000000, 0xFF000000,
            0xFFECEEEC, 0xFF4C9AEC, 0xFF787CEC, 0xFFB062EC, 0xFFE454EC, 0xFFEC58B4, 0xFFEC6A64, 0xFFD48820,
            0xFFA0AA00, 0xFF74C400, 0xFF4CD020, 0xFF38CC6C, 0xFF38B4CC, 0xFF3C3C3C, 0xFF000000, 0xFF000000,
            0xFFECEEEC, 0xFFA8CCEC, 0xFFBCBCEC, 0xFFD4B2EC, 0xFFECAEEC, 0xFFECAED4, 0xFFECB4B0, 0xFFE4C490,
            0xFFCCD278, 0xFFB4DE78, 0xFFA8E290, 0xFF98E2B4, 0xFFA0D6E4, 0xFFA0A2A0, 0xFF000000, 0xFF000000,
        };

        /// <summary>
        /// Converts a frame of palette indices (<see cref="NES.Screen"/>) to ARGB pixels.
        /// </summary>
        public static void ToArgb(ReadOnlySpan<byte> screen, Span<uint> pixels)
        {
            var palette = Argb;
            for (int i = 0; i < screen.Length; i++)
            {
                pixels[i] = palette[screen[i] & 0x3F];
            }
        }

        /// <summary>
        /// Converts a frame of palette indices to RGBA bytes (R, G, B, A per pixel), the layout browsers' ImageData uses.
        /// </summary>
        public static void ToRgba(ReadOnlySpan<byte> screen, Span<byte> rgba)
        {
            var palette = Argb;
            for (int i = 0, o = 0; i < screen.Length; i++, o += 4)
            {
                var color = palette[screen[i] & 0x3F];
                rgba[o] = (byte)(color >> 16);
                rgba[o + 1] = (byte)(color >> 8);
                rgba[o + 2] = (byte)color;
                rgba[o + 3] = 0xFF;
            }
        }
    }
}