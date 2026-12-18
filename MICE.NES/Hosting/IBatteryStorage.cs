using System;

namespace MICE.Nintendo.Hosting
{
    /// <summary>
    /// Keeps battery-backed cartridge RAM between sessions. Front ends pick where: files on desktop, browser storage on the web.
    /// </summary>
    public interface IBatteryStorage
    {
        /// <summary>
        /// Loads the saved RAM for <paramref name="key"/>, or returns null if there is none.
        /// </summary>
        byte[]? Load(string key);

        /// <summary>
        /// Saves the RAM for <paramref name="key"/>.
        /// </summary>
        void Save(string key, ReadOnlySpan<byte> data);
    }
}
