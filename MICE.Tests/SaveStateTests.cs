using MICE.Nintendo;
using MICE.Nintendo.Components;
using MICE.Nintendo.Hosting;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace MICE.Tests
{
    /// <summary>
    /// Save state tests: a state saved after a run, loaded back (into the same machine and into a new one), must replay the
    /// following frames exactly: same screen, RAM and sound every frame, and the same machine state at the end.
    /// </summary>
    public static class SaveStateTests
    {
        // Frames run before saving (past the title screens into play), and frames replayed after it.
        private const int FramesBeforeSave = 900;
        private const int FramesAfterSave = 300;

        // For the mid-frame states: CPU instructions run after a frame ends, before saving (about half a frame).
        private const int MidFrameInstructions = 5000;

        private const int TimingRepeats = 500;

        private sealed record Rom(string Name, string Path, MemoryMapperIds Mapper);

        // ROMs the repo's tools and front ends already use (MICE.Benchmark, MICE.TestApp, MICE.ML), plus a game for each
        // other mapper found in the ROM library (MMC5, FME7 and VRC6 with their sound chips).
        private static readonly Rom[] Roms =
        {
            new("NROM Super Mario Bros", "Super Mario Bros.nes", MemoryMapperIds.NROM2),
            new("NROM Donkey Kong", @"World\Donkey Kong (JU).nes", MemoryMapperIds.NROM2),
            new("MMC1 Zelda", @"USA\Legend of Zelda, The (U) (PRG 1).nes", MemoryMapperIds.MMC1),
            new("MMC1 Bionic Commando", @"USA\Bionic Commando (U).nes", MemoryMapperIds.MMC1),
            new("UNROM Mega Man", @"USA\Mega Man (U).nes", MemoryMapperIds.UNROM),
            new("CNROM Gradius", @"USA\Gradius (U).nes", MemoryMapperIds.CNROM),
            new("AxROM Battletoads", @"USA\Battletoads (U).nes", MemoryMapperIds.AOROM),
            new("MMC3 Kirby's Adventure", @"USA\Kirby's Adventure (U) (PRG 1) [!].nes", MemoryMapperIds.MMC3),
            new("MMC2 Punch-Out", @"USA\Mike Tyson's Punch-Out!! (U) (PRG 1).nes", MemoryMapperIds.MMC2),
            new("MMC5 Castlevania III", @"Europe\Castlevania 3 - Dracula's Curse (E).nes", MemoryMapperIds.MMC5),
            new("FME7 Mr. Gimmick", @"Europe\Mr. Gimmick (E) [!].nes", MemoryMapperIds.SunSoft5FME7),
            new("VRC6 Akumajou Densetsu", @"Translated\Akumajou Densetsu (J) [T-Eng1.0].nes", MemoryMapperIds.VRC6),
            new("GNROM Dragon Ball", @"Translated\Dragon Ball - Shen Long no Nazo (J) [T-Eng].nes", MemoryMapperIds.GNROM),
            new("ColorDreams Crystal Mines", @"USA\Crystal Mines (U).nes", MemoryMapperIds.ColorDreams),
            new("Camerica Fire Hawk", @"USA\Fire Hawk (U).nes", MemoryMapperIds.Camerica),
            new("Sunsoft-4 After Burner", @"USA\After Burner (U).nes", MemoryMapperIds.SunSoft4),
            new("RAMBO-1 Klax", @"USA\Klax (U).nes", MemoryMapperIds.RAMBO1),
            new("Bandai FCG Dragon Ball Z", @"Translated\Dragon Ball Z - Kyoushuu! Saiya Jin (J) [T-Eng1.1].nes", MemoryMapperIds.Bandai),
            new("Irem G101 Kaiketsu Yanchamaru 2", @"Translated\Kaiketsu Yanchamaru 2 - Karakuri Land (J) [T-Eng1.01].nes", MemoryMapperIds.G101),
            new("VRC2a TwinBee 3", @"Translated\TwinBee 3 - Poko Poko Dai Maou (J) [T-Eng1.02].nes", MemoryMapperIds.VRC2a),
            new("VRC2a (mapper 23) Akumajou Special", @"Translated\Akumajou Special - Boku Dracula Kun (J) [T-Eng].nes", MemoryMapperIds.VRC2a2),
        };

        public static IEnumerable<TestCase> GetTests(string romFolder)
        {
            foreach (var rom in Roms)
            {
                var path = System.IO.Path.Combine(romFolder, rom.Path);
                yield return new TestCase($"SaveState replays exactly at a frame boundary: {rom.Name}", () => TestReplay(rom, path, isMidFrame: false));
                yield return new TestCase($"SaveState replays exactly mid-frame: {rom.Name}", () => TestReplay(rom, path, isMidFrame: true));
            }

            yield return new TestCase("SaveState is refused by another ROM, another version, or when truncated", () => TestRefusals(romFolder));
        }

        private static string TestReplay(Rom rom, string path, bool isMidFrame)
        {
            Assert.FileExists(path);

            var machine = CreateMachine(path);
            Assert.True(machine.Cartridge!.MapperId == rom.Mapper, $"{rom.Path} has mapper {machine.Cartridge.MapperId}, expected {rom.Mapper}.");

            var audio = new float[4096];
            for (int frame = 0; frame < FramesBeforeSave; frame++)
            {
                RunFrame(machine, frame, audio);
            }

            if (isMidFrame)
            {
                for (int i = 0; i < MidFrameInstructions; i++)
                {
                    machine.NES.Step();
                }

                // Sound already made is the host's, not part of the state (loading drops it): take it out first.
                machine.ReadAudio(audio);
            }

            var state = machine.SaveState();
            var expected = Record(machine, audio);
            var expectedEnd = machine.SaveState();

            // The same machine, sent back in time.
            machine.LoadState(state);
            Assert.True(machine.SaveState().AsSpan().SequenceEqual(state), "Saving straight after loading doesn't give back the same state.");
            Compare(expected, Record(machine, audio), "same machine");
            Assert.True(machine.SaveState().AsSpan().SequenceEqual(expectedEnd), "Same machine: the machine state after the replay differs.");

            // A new machine that has only had the ROM loaded (LoadState powers it on).
            var fresh = CreateMachine(path, powerOn: false);
            fresh.LoadState(state);
            Compare(expected, Record(fresh, audio), "new machine");
            Assert.True(fresh.SaveState().AsSpan().SequenceEqual(expectedEnd), "New machine: the machine state after the replay differs.");

            if (isMidFrame)
            {
                return $"mapper {rom.Mapper}, state {state.Length:N0} bytes, {FramesAfterSave} frames replayed twice";
            }

            // Timings, on the machine as it is now (in play).
            machine.LoadState(state);
            var saveTime = Stopwatch.StartNew();
            byte[] saved = state;
            for (int i = 0; i < TimingRepeats; i++)
            {
                saved = machine.SaveState();
            }

            saveTime.Stop();

            var loadTime = Stopwatch.StartNew();
            for (int i = 0; i < TimingRepeats; i++)
            {
                machine.LoadState(saved);
            }

            loadTime.Stop();

            var frameTime = Stopwatch.StartNew();
            for (int frame = 0; frame < 60; frame++)
            {
                RunFrame(machine, FramesBeforeSave + frame, audio);
            }

            frameTime.Stop();

            return $"mapper {rom.Mapper}, state {state.Length:N0} bytes, save {saveTime.Elapsed.TotalMicroseconds / TimingRepeats:0} us, " +
                $"load {loadTime.Elapsed.TotalMicroseconds / TimingRepeats:0} us, frame {frameTime.Elapsed.TotalMicroseconds / 60:0} us";
        }

        private static string TestRefusals(string romFolder)
        {
            var zeldaPath = System.IO.Path.Combine(romFolder, Roms[2].Path);
            var marioPath = System.IO.Path.Combine(romFolder, Roms[0].Path);
            Assert.FileExists(zeldaPath);
            Assert.FileExists(marioPath);

            var zelda = CreateMachine(zeldaPath);
            var audio = new float[4096];
            for (int frame = 0; frame < 60; frame++)
            {
                RunFrame(zelda, frame, audio);
            }

            var state = zelda.SaveState();

            var mario = CreateMachine(marioPath);
            Assert.Throws<InvalidDataException>(() => mario.LoadState(state), "A Zelda state was loaded into Super Mario Bros.");

            var otherVersion = (byte[])state.Clone();
            otherVersion[8]++;
            Assert.Throws<InvalidDataException>(() => zelda.LoadState(otherVersion), "A state with another format version was loaded.");

            Assert.Throws<InvalidDataException>(() => zelda.LoadState(state.AsSpan(0, state.Length - 1)), "A truncated state was loaded.");
            Assert.Throws<InvalidDataException>(() => zelda.LoadState(new byte[16]), "Zeros were loaded as a state.");

            // The refusals before anything was read leave Zelda as it was; the truncated one needs the state loaded again.
            zelda.LoadState(state);
            Assert.True(zelda.SaveState().AsSpan().SequenceEqual(state), "The state doesn't load after the refusals.");
            return string.Empty;
        }

        private static NESMachine CreateMachine(string path, bool powerOn = true)
        {
            var machine = new NESMachine();
            machine.LoadFile(path, useBatteryFiles: false);
            machine.IsAudioEnabled = true;
            if (powerOn)
            {
                machine.PowerOn();
            }

            return machine;
        }

        /// <summary>
        /// Runs a frame with the buttons for that frame, then drains the sound it made into <paramref name="audio"/>.
        /// </summary>
        private static int RunFrame(NESMachine machine, int frame, float[] audio)
        {
            machine.SetButtons(GetButtons(frame));
            machine.RunFrame();
            return machine.ReadAudio(audio);
        }

        /// <summary>
        /// The fixed input sequence: Start for a few frames every 2 seconds (to get through title screens and menus), and
        /// otherwise buttons that change every 8 frames, from a hash of the frame number.
        /// </summary>
        private static NESInputs GetButtons(int frame)
        {
            if (frame % 120 < 4)
            {
                return NESInputs.Start;
            }

            var hash = (uint)(frame / 8) * 2654435761u;
            hash ^= hash >> 15;
            var buttons = (NESInputs)0;
            if ((hash & 0x01) != 0) buttons |= NESInputs.A;
            if ((hash & 0x02) != 0) buttons |= NESInputs.B;
            buttons |= (hash >> 2 & 0x03) switch
            {
                0 => NESInputs.Right,
                1 => NESInputs.Left,
                2 => NESInputs.Up,
                _ => NESInputs.Down,
            };

            return buttons;
        }

        /// <summary>
        /// Runs <see cref="FramesAfterSave"/> frames from the saved point, hashing each frame's screen, RAM and sound.
        /// </summary>
        private static ulong[] Record(NESMachine machine, float[] audio)
        {
            var hashes = new ulong[FramesAfterSave];
            for (int i = 0; i < FramesAfterSave; i++)
            {
                var samples = RunFrame(machine, FramesBeforeSave + i, audio);
                var hash = Fnv1a(machine.Screen, 14695981039346656037UL);
                hash = Fnv1a(machine.RAM, hash);
                hashes[i] = Fnv1a(MemoryMarshal.AsBytes(audio.AsSpan(0, samples)), hash);
            }

            return hashes;
        }

        private static void Compare(ulong[] expected, ulong[] actual, string run)
        {
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.True(expected[i] == actual[i], $"{run}: frame {i + 1} after the save differs (screen, RAM or sound).");
            }
        }

        private static ulong Fnv1a(ReadOnlySpan<byte> data, ulong hash)
        {
            foreach (var b in data)
            {
                hash = (hash ^ b) * 1099511628211UL;
            }

            return hash;
        }
    }
}
