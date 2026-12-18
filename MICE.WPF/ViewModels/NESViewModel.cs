using MICE.Common.Interfaces;
using MICE.Components;
using MICE.CPU.MOS6502;
using MICE.Nintendo;
using MICE.Nintendo.Components;
using MICE.Nintendo.Hosting;
using MICE.Nintendo.Loaders;
using MICE.PPU.RicohRP2C02;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Range = MICE.Common.Misc.Range;

namespace MICE.WPF.ViewModels
{
    public class NESViewModel : INotifyPropertyChanged, ISystem
    {
        private static class Constants
        {
            public const int SampleRate = 48000;

            // About 3 frames of audio queued: enough to ride out hiccups, little enough to keep latency around 50 ms.
            public const int TargetQueuedBytes = SampleRate / 60 * 3 * sizeof(float);
        }

        private CancellationTokenSource? emulationCancellation;
        private Task? emulationTask;

        private readonly NESMachine machine = new NESMachine();
        private readonly SdlAudioOutput? audio;
        private readonly float[] samples = new float[8192];

        public NESViewModel()
        {
            this.audio = SdlAudioOutput.Open(Constants.SampleRate);
            this.machine.IsAudioEnabled = this.audio != null;
            this.machine.AudioSampleRate = Constants.SampleRate;
        }

        /// <summary>
        /// Gets the emulated system (for the memory viewer).
        /// </summary>
        public NES NES => this.machine.NES;

        public byte[] ScreenData => this.machine.Screen;

        /// <summary>
        /// Gets or sets whether the sound is muted.
        /// </summary>
        public bool IsMuted { get; set; }

        private NESInputs inputs;

        private NESCartridge cartridge;
        public NESCartridge Cartridge
        {
            get => this.cartridge;
            private set
            {
                this.cartridge = value;
                this.NotifyPropertyChanged();
            }
        }

        /// <summary>
        /// Gets the file name (without extension) of the loaded cartridge.
        /// </summary>
        public string CartridgeName { get; private set; } = string.Empty;

        public bool IsPoweredOn
        {
            get => this.machine.IsPoweredOn;
            set
            {
                if (value)
                {
                    this.PowerOn();
                }
                else
                {
                    this.PowerOff();
                }
            }
        }

        private bool isPaused;
        public bool IsPaused
        {
            get => this.isPaused;
            set
            {
                this.isPaused = value;
                this.NotifyPropertyChanged();
            }
        }

        public string Name => this.NES.Name;

        public IEnumerable<IMICEComponent> Components => this.NES.Components;

        public void LoadCartridge(string fileName)
        {
            this.StopEmulation();

            this.machine.LoadFile(fileName);
            this.Cartridge = this.machine.Cartridge!;
            this.CartridgeName = System.IO.Path.GetFileNameWithoutExtension(fileName);

            this.PowerOn();
        }

        public void PowerOn()
        {
            if (this.Cartridge == null)
            {
                return;
            }

            this.StopEmulation();

            this.machine.PowerOn();
            this.IsPaused = false;
            this.NotifyPropertyChanged(nameof(this.IsPoweredOn));

            this.StartEmulation();
        }

        public Task Run()
        {
            this.StartEmulation();
            return this.emulationTask!;
        }

        public void Step() => this.NES.Step();

        /// <summary>
        /// Presses the reset button (RAM is kept).
        /// </summary>
        public void Reset()
        {
            this.StopEmulation();
            this.machine.SoftReset();
            this.StartEmulation();
        }

        /// <summary>
        /// Power-cycles the console.
        /// </summary>
        public void HardReset() => this.PowerOn();

        public void PowerOff()
        {
            this.StopEmulation();

            // Powering off also saves battery-backed RAM.
            this.machine.PowerOff();
            this.audio?.Clear();
            this.IsPaused = false;
            this.NotifyPropertyChanged(nameof(this.IsPoweredOn));
        }

        public void Pause(bool isPaused = true) => this.IsPaused = isPaused;

        /// <summary>
        /// Updates controller 1 from a keyboard key. Returns true if the key is mapped to a button.
        /// Mapping matches MICE.TestApp: arrows, Z = B, X = A, Tab = Select, Enter = Start.
        /// </summary>
        public bool SetKey(Key key, bool isPressed)
        {
            NESInputs button;

            switch (key)
            {
                case Key.Z: button = NESInputs.B; break;
                case Key.X: button = NESInputs.A; break;
                case Key.Tab: button = NESInputs.Select; break;
                case Key.Enter: button = NESInputs.Start; break;
                case Key.Up: button = NESInputs.Up; break;
                case Key.Down: button = NESInputs.Down; break;
                case Key.Left: button = NESInputs.Left; break;
                case Key.Right: button = NESInputs.Right; break;
                default: return false;
            }

            this.inputs = isPressed
                ? this.inputs | button
                : this.inputs & ~button;

            this.InputChanged(this.inputs);
            return true;
        }

        private void StartEmulation()
        {
            this.StopEmulation();

            this.emulationCancellation = new CancellationTokenSource();
            var token = this.emulationCancellation.Token;

            this.emulationTask = Task.Factory.StartNew(
                () => this.RunFrames(token),
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        private void StopEmulation()
        {
            if (this.emulationCancellation == null)
            {
                return;
            }

            this.emulationCancellation.Cancel();
            this.emulationTask?.Wait();

            this.emulationCancellation.Dispose();
            this.emulationCancellation = null;
            this.emulationTask = null;
        }

        /// <summary>
        /// Runs the emulator at the NES's own frame rate. With sound, the sound card sets the pace: a frame runs whenever
        /// the queue drops below a few frames. Without it, a timer does.
        /// </summary>
        private void RunFrames(CancellationToken token)
        {
            if (this.audio != null)
            {
                this.RunFramesWithAudio(token);
                return;
            }

            var frameTime = TimeSpan.FromSeconds(1.0 / NESMachine.FramesPerSecond);
            var clock = Stopwatch.StartNew();
            var nextFrame = frameTime;

            while (!token.IsCancellationRequested)
            {
                if (this.IsPaused)
                {
                    token.WaitHandle.WaitOne(10);
                    clock.Restart();
                    nextFrame = frameTime;
                    continue;
                }

                this.machine.RunFrame();
                this.machine.ReadAudio(this.samples);

                // If the emulator fell more than a few frames behind, don't try to catch up all at once.
                if (clock.Elapsed - nextFrame > frameTime * 4)
                {
                    nextFrame = clock.Elapsed;
                }

                // Sleep in short steps (Windows sleeps are coarse), then spin for the last bit.
                while (nextFrame - clock.Elapsed > TimeSpan.FromMilliseconds(2) && !token.IsCancellationRequested)
                {
                    token.WaitHandle.WaitOne(1);
                }

                while (clock.Elapsed < nextFrame && !token.IsCancellationRequested)
                {
                    Thread.SpinWait(100);
                }

                nextFrame += frameTime;
            }
        }

        private void RunFramesWithAudio(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                if (this.IsPaused)
                {
                    this.audio!.Clear();
                    token.WaitHandle.WaitOne(10);
                    continue;
                }

                this.machine.RunFrame();

                int count;
                while ((count = this.machine.ReadAudio(this.samples)) > 0)
                {
                    if (this.IsMuted)
                    {
                        Array.Clear(this.samples, 0, count);
                    }

                    this.audio!.Push(this.samples.AsSpan(0, count));
                }

                while (this.audio!.QueuedBytes > Constants.TargetQueuedBytes && !token.IsCancellationRequested)
                {
                    token.WaitHandle.WaitOne(1);
                }
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void NotifyPropertyChanged([CallerMemberName] String propertyName = "")
            => this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        public void InputChanged(object inputs) => this.machine.SetButtons((NESInputs)inputs);

        public ILoader GetLoader() => this.NES.GetLoader();

        public void Load<TCartridge>(TCartridge cartridge)
        {
            this.StopEmulation();

            this.Cartridge = cartridge as NESCartridge;
            this.NES.Load(cartridge);
        }

        /// <summary>
        /// Stops the emulation and closes the audio device (when the window closes).
        /// </summary>
        public void Shutdown()
        {
            this.PowerOff();
            this.audio?.Dispose();
        }
    }
}
