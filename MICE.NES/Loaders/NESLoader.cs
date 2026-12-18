using MICE.Common.Interfaces;
using MICE.Nintendo.Hosting;
using System.IO;

namespace MICE.Nintendo.Loaders
{
    /// <summary>
    /// Loads and parses iNES files (*.nes).
    /// Also, provides mappable Memory segments for a MemoryMapper to map into.
    /// </summary>
    public class NESLoader : ILoader
    {
        /// <summary>
        /// Gets or sets whether battery-backed PRG-RAM is kept in a .sav file next to the ROM (loaded now, saved by the NES).
        /// Turn it off for tools that shouldn't touch save files.
        /// </summary>
        public bool UseBatteryFiles { get; set; } = true;

        public TCartridge Load<TCartridge>(string filePath)
            where TCartridge : ICartridge
        {
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException($"Unable to find file at: {filePath}");
            }

            var cartridge = NESLoader.CreateCartridge(File.ReadAllBytes(filePath));

            if (this.UseBatteryFiles && cartridge is NESCartridge nesCartridge && nesCartridge.HasBattery)
            {
                nesCartridge.UseBatteryStorage(FileBatteryStorage.Instance, FileBatteryStorage.KeyForRom(filePath));
            }

            return (TCartridge)cartridge;
        }

        public static ICartridge CreateCartridge(byte[] bytes)
        {
            // We only suppport iNES format for now...eventually parse and handle unf and other iNES versions;
            INESFile file = new INESFile().Parse(bytes);

            var cartridge = file.LoadCartridge();

            return cartridge;
        }
    }
}
