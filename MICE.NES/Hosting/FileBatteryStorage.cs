using System;
using System.IO;

namespace MICE.Nintendo.Hosting
{
    /// <summary>
    /// Battery storage in files: the key is the file path (usually the ROM's path with a .sav extension). Saves are written
    /// to a temporary file first and moved over the old one, so a crash can't leave half a save.
    /// </summary>
    public sealed class FileBatteryStorage : IBatteryStorage
    {
        public static FileBatteryStorage Instance { get; } = new FileBatteryStorage();

        /// <summary>
        /// Gets the key (file path) for a ROM file's save.
        /// </summary>
        public static string KeyForRom(string romPath) => Path.ChangeExtension(romPath, ".sav");

        public byte[]? Load(string key) => File.Exists(key) ? File.ReadAllBytes(key) : null;

        public void Save(string key, ReadOnlySpan<byte> data)
        {
            var temporaryPath = key + ".tmp";
            File.WriteAllBytes(temporaryPath, data.ToArray());
            File.Move(temporaryPath, key, overwrite: true);
        }
    }
}
