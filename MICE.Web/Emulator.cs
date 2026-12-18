using MICE.Nintendo.Components;
using MICE.Nintendo.Hosting;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace MICE.Web
{
    /// <summary>
    /// The emulator as the browser page sees it. JavaScript (wwwroot/js/mice.js) owns timing, input, the canvas and the
    /// audio worklet: on each animation frame it calls <see cref="RunFrames"/>, which runs the NES and hands the picture
    /// and samples back through <see cref="DrawFrame"/> and <see cref="PushAudio"/> (memory views; samples go as the bytes\n    /// of 32-bit floats, since memory views carry bytes, ints and doubles only).
    /// </summary>
    [SupportedOSPlatform("browser")]
    public static partial class Emulator
    {
        private const string Module = "mice";

        private static readonly NESMachine Machine = new NESMachine();
        private static readonly byte[] Rgba = new byte[NESMachine.ScreenWidth * NESMachine.ScreenHeight * 4];
        private static readonly float[] Samples = new float[8192];
        private static readonly IBatteryStorage BatteryStorage = new BrowserBatteryStorage();

        [JSImport("init", Module)]
        public static partial Task Init(string canvasId);

        [JSImport("drawFrame", Module)]
        private static partial void DrawFrame([JSMarshalAs<JSType.MemoryView>] Span<byte> rgba);

        [JSImport("pushAudio", Module)]
        private static partial void PushAudio([JSMarshalAs<JSType.MemoryView>] Span<byte> samples);

        [JSImport("startAudio", Module)]
        private static partial int StartAudio();

        [JSImport("setRunning", Module)]
        public static partial void SetRunning(bool isRunning);

        [JSImport("setMuted", Module)]
        public static partial void SetMuted(bool isMuted);

        [JSImport("setIntegerScaling", Module)]
        public static partial void SetIntegerScaling(bool isIntegerScaling);

        [JSImport("toggleFullscreen", Module)]
        public static partial void ToggleFullscreen();

        [JSImport("loadSave", Module)]
        internal static partial string? LoadSave(string key);

        [JSImport("storeSave", Module)]
        internal static partial void StoreSave(string key, string base64);

        public static bool IsPoweredOn => Machine.IsPoweredOn;

        /// <summary>
        /// Loads a ROM image and powers on. Must be called from a user action (a click or a file pick), so the browser
        /// lets the audio start.
        /// </summary>
        public static void Load(byte[] rom, string fileName)
        {
            var sampleRate = StartAudio();
            Machine.IsAudioEnabled = sampleRate > 0;
            if (sampleRate > 0)
            {
                Machine.AudioSampleRate = sampleRate;
            }

            Machine.LoadRom(rom, BatteryStorage, "mice-save:" + fileName);
            Machine.PowerOn();
            SetRunning(true);
        }

        public static void SoftReset() => Machine.SoftReset();

        public static void HardReset() => Machine.HardReset();

        public static void PowerOff()
        {
            SetRunning(false);
            Machine.PowerOff();
            Array.Clear(Rgba);
            DrawFrame(Rgba);
        }

        /// <summary>
        /// Runs <paramref name="count"/> NES frames with the given controller buttons, then draws the last one.
        /// </summary>
        [JSExport]
        public static void RunFrames(int count, int buttons)
        {
            if (!Machine.IsPoweredOn || count <= 0)
            {
                return;
            }

            Machine.SetButtons((NESInputs)buttons);
            for (int i = 0; i < count; i++)
            {
                Machine.RunFrame();

                int samples;
                while ((samples = Machine.ReadAudio(Samples)) > 0)
                {
                    PushAudio(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Samples.AsSpan(0, samples)));
                }
            }

            Machine.CopyScreenRgba(Rgba);
            DrawFrame(Rgba);
        }

        /// <summary>
        /// Saves battery-backed RAM now (called when the page is hidden or closed).
        /// </summary>
        [JSExport]
        public static void FlushSave() => Machine.Cartridge?.SaveBatteryRAM();

        /// <summary>
        /// Keeps battery saves in the browser's localStorage, base64-encoded.
        /// </summary>
        private sealed class BrowserBatteryStorage : IBatteryStorage
        {
            public byte[]? Load(string key)
            {
                var data = LoadSave(key);
                return data == null ? null : Convert.FromBase64String(data);
            }

            public void Save(string key, ReadOnlySpan<byte> data) => StoreSave(key, Convert.ToBase64String(data));
        }
    }
}
