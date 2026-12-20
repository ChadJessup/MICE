using System.IO.Compression;
using System.Text;
using MICE.Nintendo.Hosting;

namespace MICE.ML
{
    /// <summary>
    /// Writes NES screens to a PNG file (8-bit RGB), using only .NET's own zlib.
    /// </summary>
    public static class PngWriter
    {
        private static readonly uint[] CrcTable = BuildCrcTable();

        /// <summary>
        /// Writes up to <paramref name="columns"/> screens per row (palette indices, 256x240 each) as one picture.
        /// The file is written next to <paramref name="path"/> first and then moved over it, so a reader never sees half a file.
        /// </summary>
        public static void WriteScreens(string path, IReadOnlyList<byte[]> screens, int columns)
        {
            int w = NESMachine.ScreenWidth, h = NESMachine.ScreenHeight;
            int rows = (screens.Count + columns - 1) / columns;
            int width = w * Math.Min(columns, screens.Count), height = h * rows;

            var raw = new byte[height * (width * 3 + 1)];
            for (int y = 0; y < height; y++)
            {
                int line = y * (width * 3 + 1);
                raw[line] = 0; // no filter
                for (int x = 0; x < width; x++)
                {
                    int index = (y / h) * columns + x / w;
                    uint color = index < screens.Count ? NESPalette.Argb[screens[index][(y % h) * w + x % w] & 0x3F] : 0;
                    int o = line + 1 + x * 3;
                    raw[o] = (byte)(color >> 16);
                    raw[o + 1] = (byte)(color >> 8);
                    raw[o + 2] = (byte)color;
                }
            }

            WriteRgb(path, width, height, raw);
        }

        /// <summary>
        /// Writes up to <paramref name="columns"/> grey pictures per row (<paramref name="size"/> x <paramref name="size"/>
        /// bytes each, 0..255), each blown up <paramref name="scale"/> times, as one picture.
        /// </summary>
        public static void WriteGrey(string path, IReadOnlyList<byte[]> pictures, int size, int columns, int scale)
        {
            int cell = size * scale;
            int rows = (pictures.Count + columns - 1) / columns;
            int width = cell * Math.Min(columns, pictures.Count), height = cell * rows;
            var raw = new byte[height * (width * 3 + 1)];
            for (int y = 0; y < height; y++)
            {
                int line = y * (width * 3 + 1);
                for (int x = 0; x < width; x++)
                {
                    int index = (y / cell) * columns + x / cell;
                    byte grey = index < pictures.Count ? pictures[index][(y % cell / scale) * size + x % cell / scale] : (byte)0;
                    int o = line + 1 + x * 3;
                    raw[o] = raw[o + 1] = raw[o + 2] = grey;
                }
            }

            WriteRgb(path, width, height, raw);
        }

        /// <summary>
        /// Writes filtered RGB rows (a 0 filter byte, then 3 bytes a pixel) as a PNG, through a file next to
        /// <paramref name="path"/> that is then moved over it, so a reader never sees half a file.
        /// </summary>
        private static void WriteRgb(string path, int width, int height, byte[] raw)
        {
            var temp = path + ".tmp";
            using (var file = File.Create(temp))
            {
                file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

                var header = new byte[13];
                WriteBigEndian(header, 0, (uint)width);
                WriteBigEndian(header, 4, (uint)height);
                header[8] = 8; // bit depth
                header[9] = 2; // RGB
                WriteChunk(file, "IHDR", header);

                using (var compressed = new MemoryStream())
                {
                    using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                    {
                        zlib.Write(raw);
                    }

                    WriteChunk(file, "IDAT", compressed.ToArray());
                }

                WriteChunk(file, "IEND", []);
                file.Flush(flushToDisk: true);
            }

            Retry.FileOperation(() => File.Move(temp, path, overwrite: true));
        }

        private static void WriteChunk(Stream stream, string type, byte[] data)
        {
            var length = new byte[4];
            WriteBigEndian(length, 0, (uint)data.Length);
            stream.Write(length);

            var typeBytes = Encoding.ASCII.GetBytes(type);
            stream.Write(typeBytes);
            stream.Write(data);

            uint crc = 0xFFFFFFFF;
            foreach (var b in typeBytes)
            {
                crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            }

            foreach (var b in data)
            {
                crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            }

            var crcBytes = new byte[4];
            WriteBigEndian(crcBytes, 0, crc ^ 0xFFFFFFFF);
            stream.Write(crcBytes);
        }

        private static void WriteBigEndian(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                }

                table[n] = c;
            }

            return table;
        }
    }
}
