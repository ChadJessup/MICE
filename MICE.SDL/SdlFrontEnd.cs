using MICE.Nintendo.Components;
using MICE.Nintendo.Hosting;
using SDL;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static SDL.SDL3;

namespace MICE.SDL
{
    /// <summary>
    /// The SDL3 desktop front end: a resizable window with the NES picture scaled to fit (nearest neighbour, optionally
    /// whole multiples only), sound through SDL's audio stream, keyboard and gamepad input, and on Windows a native menu bar.
    /// Timing follows the audio: a frame runs whenever the audio queue drops below a few frames, which keeps the emulator at
    /// the NES's own speed without drift; when sound is unavailable a timer paces it instead.
    /// </summary>
    public sealed unsafe class SdlFrontEnd : IDisposable
    {
        private const int SampleRate = 48000;

        // About 3 frames of audio queued: enough to ride out hiccups, little enough to keep latency around 50 ms.
        private const int TargetQueuedBytes = SampleRate / 60 * 3 * sizeof(float);

        private static readonly ConcurrentQueue<string> ChosenFiles = new ConcurrentQueue<string>();

        // Kept alive for the file dialog, which may outlive the call that opens it.
        private static readonly IntPtr FilterName = Marshal.StringToCoTaskMemUTF8("NES ROMs");
        private static readonly IntPtr FilterPattern = Marshal.StringToCoTaskMemUTF8("nes");

        private readonly NESMachine machine = new NESMachine();
        private readonly uint[] pixels = new uint[NESMachine.ScreenWidth * NESMachine.ScreenHeight];
        private readonly float[] samples = new float[8192];
        private readonly List<IntPtr> gamepads = new List<IntPtr>();

        private SDL_Window* window;
        private SDL_Renderer* renderer;
        private SDL_Texture* texture;
        private SDL_AudioStream* audioStream;
        private WindowsMenu? menu;

        private bool isRunning = true;
        private bool isPaused;
        private bool isMuted;
        private bool isIntegerScaling = true;
        private bool isFullscreen;
        private int scale = 3;
        private string romName = string.Empty;
        private NESInputs keyboardButtons;

        private readonly Stopwatch titleClock = Stopwatch.StartNew();
        private long titleFrames;

        public void Run(string? romPath)
        {
            if (!SDL_Init(SDL_InitFlags.SDL_INIT_VIDEO | SDL_InitFlags.SDL_INIT_AUDIO | SDL_InitFlags.SDL_INIT_GAMEPAD))
            {
                throw new InvalidOperationException("SDL_Init failed: " + SDL_GetError());
            }

            this.window = SDL_CreateWindow("MICE", NESMachine.ScreenWidth * this.scale, NESMachine.ScreenHeight * this.scale, SDL_WindowFlags.SDL_WINDOW_RESIZABLE);
            this.renderer = SDL_CreateRenderer(this.window, (byte*)null);
            this.texture = SDL_CreateTexture(this.renderer, SDL_PixelFormat.SDL_PIXELFORMAT_ARGB8888, SDL_TextureAccess.SDL_TEXTUREACCESS_STREAMING, NESMachine.ScreenWidth, NESMachine.ScreenHeight);
            SDL_SetTextureScaleMode(this.texture, SDL_ScaleMode.SDL_SCALEMODE_NEAREST);
            SDL_SetWindowMinimumSize(this.window, NESMachine.ScreenWidth, NESMachine.ScreenHeight);
            this.ApplyPresentation();

            if (OperatingSystem.IsWindows())
            {
                var hwnd = SDL_GetPointerProperty(SDL_GetWindowProperties(this.window), "SDL.window.win32.hwnd", IntPtr.Zero);
                if (hwnd != IntPtr.Zero)
                {
                    this.menu = new WindowsMenu(hwnd);
                    this.SetScale(this.scale);
                }
            }

            this.OpenAudio();
            this.machine.IsAudioEnabled = this.audioStream != null;
            this.machine.AudioSampleRate = SampleRate;
            this.UpdateMenuChecks();

            if (romPath != null)
            {
                this.LoadRom(romPath);
            }

            this.MainLoop();
        }

        private void OpenAudio()
        {
            var spec = new SDL_AudioSpec { format = SDL_AudioFormat.SDL_AUDIO_F32LE, channels = 1, freq = SampleRate };
            this.audioStream = SDL_OpenAudioDeviceStream(SDL_AUDIO_DEVICE_DEFAULT_PLAYBACK, &spec, null, IntPtr.Zero);
            if (this.audioStream != null)
            {
                SDL_ResumeAudioStreamDevice(this.audioStream);
            }
        }

        private void MainLoop()
        {
            var frameTicks = (ulong)(1_000_000_000 / NESMachine.FramesPerSecond);
            var nextFrame = SDL_GetTicksNS();

            while (this.isRunning)
            {
                this.HandleEvents();
                if (!this.isRunning)
                {
                    break;
                }

                if (!this.machine.IsPoweredOn || this.isPaused)
                {
                    this.Render();
                    SDL_DelayNS(16_000_000);
                    nextFrame = SDL_GetTicksNS();
                    continue;
                }

                this.machine.SetButtons(this.keyboardButtons | this.ReadGamepads());
                this.machine.RunFrame();
                this.PushAudio();
                this.Render();
                this.UpdateTitle();

                if (this.audioStream != null)
                {
                    // Wait for the sound card to play the queue down: it sets the pace.
                    while (SDL_GetAudioStreamQueued(this.audioStream) > TargetQueuedBytes && this.isRunning)
                    {
                        SDL_DelayNS(1_000_000);
                    }
                }
                else
                {
                    nextFrame += frameTicks;
                    var now = SDL_GetTicksNS();
                    if (nextFrame > now)
                    {
                        SDL_DelayNS(nextFrame - now);
                    }
                    else if (now - nextFrame > frameTicks * 4)
                    {
                        nextFrame = now;
                    }
                }
            }
        }

        private void PushAudio()
        {
            int count;
            while ((count = this.machine.ReadAudio(this.samples)) > 0)
            {
                if (this.audioStream == null)
                {
                    continue;
                }

                if (this.isMuted)
                {
                    Array.Clear(this.samples, 0, count);
                }

                fixed (float* data = this.samples)
                {
                    SDL_PutAudioStreamData(this.audioStream, (IntPtr)data, count * sizeof(float));
                }
            }
        }

        private void Render()
        {
            if (this.machine.IsPoweredOn)
            {
                this.machine.CopyScreenArgb(this.pixels);
            }
            else
            {
                Array.Clear(this.pixels);
            }

            fixed (uint* data = this.pixels)
            {
                SDL_UpdateTexture(this.texture, null, (IntPtr)data, NESMachine.ScreenWidth * sizeof(uint));
            }

            SDL_SetRenderDrawColor(this.renderer, 0, 0, 0, 255);
            SDL_RenderClear(this.renderer);
            SDL_RenderTexture(this.renderer, this.texture, null, null);
            SDL_RenderPresent(this.renderer);
        }

        private void HandleEvents()
        {
            SDL_Event e;
            while (SDL_PollEvent(&e))
            {
                switch ((SDL_EventType)e.type)
                {
                    case SDL_EventType.SDL_EVENT_QUIT:
                        this.isRunning = false;
                        break;
                    case SDL_EventType.SDL_EVENT_KEY_DOWN:
                    case SDL_EventType.SDL_EVENT_KEY_UP:
                        this.HandleKey(e.key);
                        break;
                    case SDL_EventType.SDL_EVENT_DROP_FILE:
                        if (e.drop.data != null)
                        {
                            ChosenFiles.Enqueue(Marshal.PtrToStringUTF8((IntPtr)e.drop.data)!);
                        }

                        break;
                    case SDL_EventType.SDL_EVENT_GAMEPAD_ADDED:
                        this.gamepads.Add((IntPtr)SDL_OpenGamepad(e.gdevice.which));
                        break;
                    case SDL_EventType.SDL_EVENT_GAMEPAD_REMOVED:
                        var removed = e.gdevice.which;
                        this.gamepads.RemoveAll(gamepad => gamepad == IntPtr.Zero || SDL_GetGamepadID((SDL_Gamepad*)gamepad) == removed);
                        break;
                }
            }

            while (WindowsMenu.TryTakeCommand(out var command))
            {
                this.Execute(command);
            }

            while (ChosenFiles.TryDequeue(out var path))
            {
                this.LoadRom(path);
            }
        }

        private void HandleKey(SDL_KeyboardEvent key)
        {
            var isDown = (bool)key.down;
            var ctrl = (key.mod & SDL_Keymod.SDL_KMOD_CTRL) != 0;
            var alt = (key.mod & SDL_Keymod.SDL_KMOD_ALT) != 0;

            if (isDown && !key.repeat)
            {
                MenuCommand? shortcut = key.scancode switch
                {
                    SDL_Scancode.SDL_SCANCODE_O when ctrl => MenuCommand.Open,
                    SDL_Scancode.SDL_SCANCODE_R when ctrl => MenuCommand.SoftReset,
                    SDL_Scancode.SDL_SCANCODE_T when ctrl => MenuCommand.HardReset,
                    SDL_Scancode.SDL_SCANCODE_I when ctrl => MenuCommand.IntegerScaling,
                    SDL_Scancode.SDL_SCANCODE_M when ctrl => MenuCommand.Mute,
                    SDL_Scancode.SDL_SCANCODE_1 when ctrl => MenuCommand.Scale1,
                    SDL_Scancode.SDL_SCANCODE_2 when ctrl => MenuCommand.Scale2,
                    SDL_Scancode.SDL_SCANCODE_3 when ctrl => MenuCommand.Scale3,
                    SDL_Scancode.SDL_SCANCODE_4 when ctrl => MenuCommand.Scale4,
                    SDL_Scancode.SDL_SCANCODE_ESCAPE => MenuCommand.Pause,
                    SDL_Scancode.SDL_SCANCODE_F11 => MenuCommand.Fullscreen,
                    SDL_Scancode.SDL_SCANCODE_RETURN when alt => MenuCommand.Fullscreen,
                    _ => null,
                };

                if (shortcut != null)
                {
                    this.Execute(shortcut.Value);
                    return;
                }
            }

            // Controller 1 on the keyboard, as in the WPF app: arrows, Z = B, X = A, Tab = Select, Enter = Start.
            NESInputs button = key.scancode switch
            {
                SDL_Scancode.SDL_SCANCODE_UP => NESInputs.Up,
                SDL_Scancode.SDL_SCANCODE_DOWN => NESInputs.Down,
                SDL_Scancode.SDL_SCANCODE_LEFT => NESInputs.Left,
                SDL_Scancode.SDL_SCANCODE_RIGHT => NESInputs.Right,
                SDL_Scancode.SDL_SCANCODE_Z => NESInputs.B,
                SDL_Scancode.SDL_SCANCODE_X => NESInputs.A,
                SDL_Scancode.SDL_SCANCODE_TAB => NESInputs.Select,
                SDL_Scancode.SDL_SCANCODE_RETURN when !alt => NESInputs.Start,
                _ => 0,
            };

            this.keyboardButtons = isDown ? this.keyboardButtons | button : this.keyboardButtons & ~button;
        }

        // Gamepads: the face buttons by position (south = B, east = A, like a NES pad held sideways), d-pad or left stick.
        private NESInputs ReadGamepads()
        {
            NESInputs buttons = 0;
            foreach (var handle in this.gamepads)
            {
                var gamepad = (SDL_Gamepad*)handle;
                if (gamepad == null)
                {
                    continue;
                }

                if (SDL_GetGamepadButton(gamepad, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_SOUTH)) buttons |= NESInputs.B;
                if (SDL_GetGamepadButton(gamepad, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_EAST)) buttons |= NESInputs.A;
                if (SDL_GetGamepadButton(gamepad, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_BACK)) buttons |= NESInputs.Select;
                if (SDL_GetGamepadButton(gamepad, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_START)) buttons |= NESInputs.Start;
                if (SDL_GetGamepadButton(gamepad, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_UP)) buttons |= NESInputs.Up;
                if (SDL_GetGamepadButton(gamepad, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_DOWN)) buttons |= NESInputs.Down;
                if (SDL_GetGamepadButton(gamepad, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_LEFT)) buttons |= NESInputs.Left;
                if (SDL_GetGamepadButton(gamepad, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_RIGHT)) buttons |= NESInputs.Right;

                const short deadZone = 16000;
                var x = SDL_GetGamepadAxis(gamepad, SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTX);
                var y = SDL_GetGamepadAxis(gamepad, SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTY);
                if (x < -deadZone) buttons |= NESInputs.Left;
                if (x > deadZone) buttons |= NESInputs.Right;
                if (y < -deadZone) buttons |= NESInputs.Up;
                if (y > deadZone) buttons |= NESInputs.Down;
            }

            return buttons;
        }

        private void Execute(MenuCommand command)
        {
            switch (command)
            {
                case MenuCommand.Open: this.ShowOpenDialog(); break;
                case MenuCommand.Exit: this.isRunning = false; break;
                case MenuCommand.Pause: this.isPaused = !this.isPaused; this.UpdateTitle(force: true); break;
                case MenuCommand.SoftReset: this.machine.SoftReset(); break;
                case MenuCommand.HardReset: this.machine.HardReset(); break;
                case MenuCommand.PowerOff: this.machine.PowerOff(); this.UpdateTitle(force: true); break;
                case MenuCommand.Scale1: this.SetScale(1); break;
                case MenuCommand.Scale2: this.SetScale(2); break;
                case MenuCommand.Scale3: this.SetScale(3); break;
                case MenuCommand.Scale4: this.SetScale(4); break;
                case MenuCommand.IntegerScaling:
                    this.isIntegerScaling = !this.isIntegerScaling;
                    this.ApplyPresentation();
                    break;
                case MenuCommand.Fullscreen:
                    this.isFullscreen = !this.isFullscreen;
                    this.menu?.SetVisible(!this.isFullscreen);
                    SDL_SetWindowFullscreen(this.window, this.isFullscreen);
                    break;
                case MenuCommand.Mute: this.isMuted = !this.isMuted; break;
            }

            this.UpdateMenuChecks();
        }

        private void SetScale(int newScale)
        {
            this.scale = newScale;
            if (this.isFullscreen)
            {
                this.isFullscreen = false;
                this.menu?.SetVisible(true);
                SDL_SetWindowFullscreen(this.window, false);
            }

            SDL_SetWindowSize(this.window, NESMachine.ScreenWidth * newScale, NESMachine.ScreenHeight * newScale);
        }

        // The picture keeps the NES's 256x240 shape, letterboxed in the window; integer scaling sticks to whole multiples.
        private void ApplyPresentation()
            => SDL_SetRenderLogicalPresentation(
                this.renderer,
                NESMachine.ScreenWidth,
                NESMachine.ScreenHeight,
                this.isIntegerScaling ? SDL_RendererLogicalPresentation.SDL_LOGICAL_PRESENTATION_INTEGER_SCALE : SDL_RendererLogicalPresentation.SDL_LOGICAL_PRESENTATION_LETTERBOX);

        private void UpdateMenuChecks()
        {
            if (this.menu == null)
            {
                return;
            }

            this.menu.SetChecked(MenuCommand.Pause, this.isPaused);
            this.menu.SetChecked(MenuCommand.IntegerScaling, this.isIntegerScaling);
            this.menu.SetChecked(MenuCommand.Fullscreen, this.isFullscreen);
            this.menu.SetChecked(MenuCommand.Mute, this.isMuted);
            this.menu.SetChecked(MenuCommand.Scale1, this.scale == 1);
            this.menu.SetChecked(MenuCommand.Scale2, this.scale == 2);
            this.menu.SetChecked(MenuCommand.Scale3, this.scale == 3);
            this.menu.SetChecked(MenuCommand.Scale4, this.scale == 4);
        }

        private void ShowOpenDialog()
        {
            var filter = new SDL_DialogFileFilter { name = (byte*)FilterName, pattern = (byte*)FilterPattern };
            delegate* unmanaged[Cdecl]<IntPtr, byte**, int, void> callback = &OnFileChosen;
            SDL_ShowOpenFileDialog(callback, IntPtr.Zero, this.window, &filter, 1, (byte*)null, false);
        }

        // May be called on another thread: the path is queued for the main loop.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void OnFileChosen(IntPtr userdata, byte** files, int filter)
        {
            if (files != null && files[0] != null)
            {
                ChosenFiles.Enqueue(Marshal.PtrToStringUTF8((IntPtr)files[0])!);
            }
        }

        private void LoadRom(string path)
        {
            try
            {
                this.machine.LoadFile(path);
                this.machine.PowerOn();
                this.romName = Path.GetFileNameWithoutExtension(path);
                this.isPaused = false;
                this.UpdateMenuChecks();
                this.UpdateTitle(force: true);
            }
            catch (Exception ex)
            {
                SDL_ShowSimpleMessageBox(SDL_MessageBoxFlags.SDL_MESSAGEBOX_ERROR, "MICE", $"Couldn't load {Path.GetFileName(path)}:\n{ex.Message}", this.window);
            }
        }

        private void UpdateTitle(bool force = false)
        {
            if (!force && this.titleClock.ElapsedMilliseconds < 1000)
            {
                return;
            }

            var frames = this.machine.FrameNumber;
            var fps = (frames - this.titleFrames) / this.titleClock.Elapsed.TotalSeconds;
            this.titleFrames = frames;
            this.titleClock.Restart();

            var title = !this.machine.IsPoweredOn ? "MICE"
                : this.isPaused ? $"MICE - {this.romName} - Paused"
                : $"MICE - {this.romName} - {fps:F1} fps";
            SDL_SetWindowTitle(this.window, title);
        }

        public void Dispose()
        {
            // Powering off saves battery-backed RAM.
            this.machine.PowerOff();

            if (this.audioStream != null)
            {
                SDL_DestroyAudioStream(this.audioStream);
            }

            foreach (var gamepad in this.gamepads)
            {
                if (gamepad != IntPtr.Zero)
                {
                    SDL_CloseGamepad((SDL_Gamepad*)gamepad);
                }
            }

            if (this.texture != null) SDL_DestroyTexture(this.texture);
            if (this.renderer != null) SDL_DestroyRenderer(this.renderer);
            if (this.window != null) SDL_DestroyWindow(this.window);
            SDL_Quit();
        }
    }
}
