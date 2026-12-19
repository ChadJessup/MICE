using MICE.Components;
using MICE.CPU.MOS6502;
using MICE.Nintendo.Components;
using MICE.Nintendo.Loaders;
using MICE.PPU.RicohRP2C02;
using System;
using Range = MICE.Common.Misc.Range;

namespace MICE.Nintendo.Hosting
{
    /// <summary>
    /// A NES as front ends use it: load a ROM, power it, run it a frame at a time, feed it buttons, and take its picture
    /// (and sound) out. It has no UI, timing or platform code of its own: the front end decides how fast to run it, where
    /// pixels and samples go, and where saves are kept.
    /// </summary>
    public sealed class NESMachine
    {
        /// <summary>
        /// The NTSC NES frame rate: 1789773 CPU cycles per second / 29780.5 CPU cycles per frame.
        /// </summary>
        public const double FramesPerSecond = 60.0988;

        public const int ScreenWidth = 256;
        public const int ScreenHeight = 240;

        private readonly KeyboardController2 controller1;

        public NESMachine()
        {
            this.NES = (NES)new SystemBuilder()
                .WithCPU<Ricoh2A03>()
                .WithLoader<NESLoader>()
                .WithMemoryMap<NESRawMemoryMap>()
                .WithComponent<RicohRP2C02>()
                .WithNESComponents()
                .Build<NES>();

            this.controller1 = new KeyboardController2(new Range(0x4016, 0x4016), "Controller 1");
            this.NES.InputHandler.SetController1(this.controller1);
        }

        /// <summary>
        /// Gets the emulated system, for debugging tools.
        /// </summary>
        public NES NES { get; }

        public NESCartridge? Cartridge { get; private set; }

        public bool IsPoweredOn { get; private set; }

        /// <summary>
        /// Gets the last finished frame: 256x240 palette indices (see <see cref="NESPalette"/>).
        /// </summary>
        public byte[] Screen => this.NES.Screen;

        /// <summary>
        /// Gets the console's 2 KB of internal RAM ($0000-$07FF), for tools that watch a game's state. Reading it has
        /// no side effects on the emulated bus; don't write to it.
        /// </summary>
        public ReadOnlySpan<byte> RAM => ((NESRawMemoryMap)this.NES.CPUMemoryMap).Data;

        /// <summary>
        /// Gets the number of frames run since power-on.
        /// </summary>
        public long FrameNumber => this.NES.CurrentFrame;

        /// <summary>
        /// Loads a ROM file. Battery saves are kept in a .sav file next to it unless <paramref name="useBatteryFiles"/> is false.
        /// </summary>
        public void LoadFile(string romPath, bool useBatteryFiles = true)
            => this.Insert(new NESLoader { UseBatteryFiles = useBatteryFiles }.Load<NESCartridge>(romPath));

        /// <summary>
        /// Loads a ROM image, keeping its battery save in <paramref name="batteryStorage"/> under <paramref name="saveKey"/> (if given).
        /// </summary>
        public void LoadRom(byte[] rom, IBatteryStorage? batteryStorage = null, string? saveKey = null)
        {
            var cartridge = (NESCartridge)NESLoader.CreateCartridge(rom);
            if (batteryStorage != null && saveKey != null && cartridge.HasBattery)
            {
                cartridge.UseBatteryStorage(batteryStorage, saveKey);
            }

            this.Insert(cartridge);
        }

        private void Insert(NESCartridge cartridge)
        {
            this.PowerOff();
            this.Cartridge = cartridge;
            this.NES.Load(cartridge);
        }

        public void PowerOn()
        {
            if (this.Cartridge == null)
            {
                return;
            }

            this.NES.PowerOn();
            this.IsPoweredOn = true;
        }

        /// <summary>
        /// Powers off, which also saves battery-backed RAM.
        /// </summary>
        public void PowerOff()
        {
            if (!this.IsPoweredOn)
            {
                return;
            }

            this.NES.PowerOff();
            this.IsPoweredOn = false;
        }

        /// <summary>
        /// Presses the reset button: the CPU restarts from the reset vector, RAM is kept.
        /// </summary>
        public void SoftReset()
        {
            if (this.IsPoweredOn)
            {
                this.NES.SoftReset();
            }
        }

        /// <summary>
        /// Power-cycles the console (battery-backed RAM is kept).
        /// </summary>
        public void HardReset()
        {
            this.PowerOff();
            this.PowerOn();
        }

        /// <summary>
        /// Runs the emulator until the next frame is finished.
        /// </summary>
        public void RunFrame()
        {
            if (this.IsPoweredOn)
            {
                this.NES.StepFrame();
            }
        }

        /// <summary>
        /// Sets the buttons held on controller 1.
        /// </summary>
        public void SetButtons(NESInputs buttons) => this.controller1.InputsChanged(buttons);

        /// <summary>
        /// Gets or sets whether the APU makes sound (off by default: it costs time every CPU cycle).
        /// </summary>
        public bool IsAudioEnabled
        {
            get => this.NES.APU.IsAudioEnabled;
            set => this.NES.APU.IsAudioEnabled = value;
        }

        /// <summary>
        /// Gets or sets the audio sample rate (default 48000 Hz).
        /// </summary>
        public int AudioSampleRate
        {
            get => this.NES.APU.SampleRate;
            set => this.NES.APU.SampleRate = value;
        }

        /// <summary>
        /// Gets the number of audio samples waiting to be read (about 800 per frame at 48 kHz).
        /// </summary>
        public int AvailableAudioSamples => this.NES.APU.AvailableSamples;

        /// <summary>
        /// Moves waiting audio samples (mono, -1..1) into <paramref name="destination"/>; returns how many.
        /// </summary>
        public int ReadAudio(Span<float> destination) => this.NES.APU.ReadSamples(destination);

        /// <summary>
        /// Writes the last frame as ARGB pixels (256x240).
        /// </summary>
        public void CopyScreenArgb(Span<uint> pixels) => NESPalette.ToArgb(this.Screen, pixels);

        /// <summary>
        /// Writes the last frame as RGBA bytes (256x240x4), the layout browsers use.
        /// </summary>
        public void CopyScreenRgba(Span<byte> rgba) => NESPalette.ToRgba(this.Screen, rgba);
    }
}
