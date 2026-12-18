using MICE.Common.Interfaces;
using MICE.Components;
using MICE.CPU.MOS6502;
using MICE.Nintendo;
using MICE.Nintendo.Components;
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
            // NTSC NES: 1789773 CPU cycles per second / 29780.5 CPU cycles per frame.
            public const double FramesPerSecond = 60.0988;
        }

        private CancellationTokenSource? emulationCancellation;
        private Task? emulationTask;

        public NESViewModel()
        {
            // Built the same way as MICE.TestApp, so all the NES components get their dependencies.
            this.NES = (NES)new SystemBuilder()
                .WithCPU<Ricoh2A03>()
                .WithLoader<NESLoader>()
                .WithMemoryMap<NESRawMemoryMap>()
                .WithComponent<RicohRP2C02>()
                .WithNESComponents()
                .Build<NES>();

            this.Controller1 = new KeyboardController2(new Range(0x4016, 0x4016), "Controller 1");
            this.NES.InputHandler.SetController1(this.Controller1);

            this.NES.StepCompleted += this.OnStepCompleted;
            this.NES.FrameFinished += this.OnFrameFinished;
            this.NES.CartridgeLoaded += this.OnCartridgeLoaded;
        }

        public NES NES { get; private set; }
        public byte[] ScreenData => this.NES.Screen;

        /// <summary>
        /// Gets the controller in port 1, fed from the keyboard.
        /// </summary>
        public KeyboardController2 Controller1 { get; }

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
            get => this.NES?.IsPoweredOn ?? false;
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

            this.Cartridge = new NESLoader().Load<NESCartridge>(fileName);
            this.CartridgeName = System.IO.Path.GetFileNameWithoutExtension(fileName);
            this.NES.Load(this.Cartridge);

            this.PowerOn();
        }

        public void PowerOn()
        {
            if (this.Cartridge == null)
            {
                return;
            }

            this.StopEmulation();

            this.NES.PowerOn();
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

        // A soft reset restarts the cartridge; NES.Reset would start NES.Run, which isn't frame limited.
        public void Reset() => this.PowerOn();

        public void PowerOff()
        {
            this.StopEmulation();

            this.NES.PowerOff();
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
        /// Runs the emulator at the NES's own frame rate, sleeping between frames.
        /// </summary>
        private void RunFrames(CancellationToken token)
        {
            var frameTime = TimeSpan.FromSeconds(1.0 / Constants.FramesPerSecond);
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

                this.NES.StepFrame();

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

        private void OnCartridgeLoaded(object sender, CartridgeLoadedArgs e)
        {
        }

        private void OnFrameFinished(object sender, FrameCompleteArgs e)
        {
        }

        private void OnStepCompleted(object sender, NintendoStepArgs e)
        {
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void NotifyPropertyChanged([CallerMemberName] String propertyName = "")
            => this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        public void InputChanged(object inputs) => this.Controller1.InputsChanged((NESInputs)inputs);

        public ILoader GetLoader() => this.NES.GetLoader();

        public void Load<TCartridge>(TCartridge cartridge)
        {
            this.StopEmulation();

            this.Cartridge = cartridge as NESCartridge;
            this.NES.Load(cartridge);
        }
    }
}
