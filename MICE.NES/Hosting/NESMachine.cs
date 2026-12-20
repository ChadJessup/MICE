using MICE.Common.SaveStates;
using MICE.Components;
using MICE.CPU.MOS6502;
using MICE.Nintendo.Components;
using MICE.Nintendo.Loaders;
using MICE.PPU.RicohRP2C02;
using System;
using System.IO;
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
        /// Gets the background tile number in each 8x8 square of the last frame (32 x 30, row by row): the screen as the
        /// game built it from tiles, without sprites.
        /// </summary>
        public byte[] BackgroundTiles => this.NES.BackgroundTiles;

        /// <summary>
        /// Gets the background palette (0-3) of each square in <see cref="BackgroundTiles"/>: the same tile drawn in
        /// another palette often means something else (ground of another kind, a dungeon's walls).
        /// </summary>
        public byte[] BackgroundPalettes => this.NES.BackgroundPalettes;

        /// <summary>
        /// Gets the 64 sprites of the last frame as the PPU's OAM holds them: y (top - 1; 0xEF or more is off screen),
        /// tile number, attributes (palette in bits 0-1, behind the background in bit 5, flipped in bits 6-7) and x.
        /// Enemies, people, items and the player are sprites.
        /// </summary>
        public byte[] Sprites => this.NES.Sprites;

        /// <summary>
        /// Gets whether sprites were switched on at the end of the last frame.
        /// </summary>
        public bool SpritesShown => this.NES.SpritesShown;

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
        /// The save state format version. Bump it whenever what any component saves changes: older states are refused.
        /// </summary>
        public const int SaveStateVersion = 1;

        // "MICENES" and a zero byte, little-endian.
        private const ulong SaveStateMagic = 0x0053454E4543494DUL;

        private readonly StateWriter stateWriter = new StateWriter();

        /// <summary>
        /// Saves the whole machine (CPU, PPU, APU, RAM, controllers and cartridge) to a byte array.
        /// <see cref="LoadState"/> puts it back, and emulation then carries on exactly as it would have from here.
        /// Call it between frames (or other steps), never from inside one.
        /// </summary>
        /// <remarks>
        /// The state is binary and versioned (<see cref="SaveStateVersion"/>), and tied to the ROM: it holds the ROM's
        /// CRC-32 and mapper, and is refused by a machine with another ROM loaded. Battery-backed RAM inside it is the
        /// RAM at the time of saving; loading doesn't touch the .sav file (the NES writes it again as usual).
        /// </remarks>
        public byte[] SaveState()
        {
            if (!this.IsPoweredOn || this.Cartridge == null)
            {
                throw new InvalidOperationException("Power the machine on with a ROM loaded before saving its state.");
            }

            var writer = this.stateWriter;
            writer.Reset();

            writer.Write(SaveStateMagic);
            writer.Write(SaveStateVersion);
            this.WriteRomIdentity(writer);

            this.NES.SaveState(writer);
            return writer.ToArray();
        }

        /// <summary>
        /// Restores a state made by <see cref="SaveState"/> from a machine with the same ROM. A machine that isn't powered
        /// on yet is powered on first, so a freshly created machine with the ROM loaded can take a state straight away.
        /// </summary>
        /// <exception cref="InvalidDataException">The state isn't a MICE NES state, is from another format version or
        /// another ROM (the machine is left untouched), or is corrupt (the machine may be left part loaded: reset it or
        /// load another state).</exception>
        public void LoadState(ReadOnlySpan<byte> state)
        {
            if (this.Cartridge == null)
            {
                throw new InvalidOperationException("Load the ROM the state was saved from before loading the state.");
            }

            var reader = new StateReader(state);
            if (state.Length < 12 || reader.ReadUInt64() != SaveStateMagic)
            {
                throw new InvalidDataException("Not a MICE NES save state.");
            }

            var version = reader.ReadInt32();
            if (version != SaveStateVersion)
            {
                throw new InvalidDataException($"Save state is format version {version}; this build reads version {SaveStateVersion}.");
            }

            this.CheckRomIdentity(ref reader);

            if (!this.IsPoweredOn)
            {
                this.PowerOn();
            }

            this.NES.LoadState(ref reader);
            if (!reader.IsAtEnd)
            {
                throw new InvalidDataException($"Save state has {state.Length - reader.Position} bytes left over after loading.");
            }
        }

        private void WriteRomIdentity(StateWriter writer)
        {
            var cartridge = this.Cartridge!;
            writer.Write(cartridge.Crc32 ?? string.Empty);
            writer.Write((int)cartridge.MapperId);
            writer.Write(cartridge.Submapper);
            writer.Write(GetProgramROMSize(cartridge));
        }

        private void CheckRomIdentity(ref StateReader reader)
        {
            var cartridge = this.Cartridge!;
            var crc = reader.ReadString();
            var mapperId = reader.ReadInt32();
            var submapper = reader.ReadInt32();
            var programROMSize = reader.ReadInt32();

            if (crc != (cartridge.Crc32 ?? string.Empty) || mapperId != (int)cartridge.MapperId
                || submapper != cartridge.Submapper || programROMSize != GetProgramROMSize(cartridge))
            {
                throw new InvalidDataException(
                    $"Save state is from another ROM (CRC-32 {crc}, mapper {mapperId}); this machine has CRC-32 {cartridge.Crc32}, mapper {(int)cartridge.MapperId}.");
            }
        }

        private static int GetProgramROMSize(NESCartridge cartridge)
        {
            var size = 0;
            foreach (var bank in cartridge.ProgramROMBanks)
            {
                size += bank.Length;
            }

            return size;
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
