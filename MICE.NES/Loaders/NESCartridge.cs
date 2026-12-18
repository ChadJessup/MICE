using MICE.Common.Interfaces;
using MICE.Nintendo.Hosting;
using MICE.Nintendo.Interfaces;
using MICE.Nintendo.Mappers;
using System;
using System.Collections.Generic;
using System.Linq;
using Serilog;

namespace MICE.Nintendo.Loaders
{
    public class NESCartridge : ICartridge
    {
        private static class Constants
        {
            // Every supported mapper, listed explicitly (no reflection, so trimmed and AOT builds such as WebAssembly keep them).
            public static Dictionary<MemoryMapperIds, Func<NESCartridge, MemoryMapperIds, IMemoryManagementController>> Mappers { get; } = new()
            {
                [MemoryMapperIds.NROM2] = (cartridge, id) => new NROM2(cartridge, id),
                [MemoryMapperIds.NROM] = (cartridge, id) => new NROM(cartridge, id),
                [MemoryMapperIds.MMC1] = (cartridge, id) => new MMC1(cartridge, id),
                [MemoryMapperIds.UNROM] = (cartridge, id) => new UNROM(cartridge, id),
                [MemoryMapperIds.CNROM] = (cartridge, id) => new CNROM(cartridge, id),
                [MemoryMapperIds.MMC3] = (cartridge, id) => new MMC3(cartridge, id),
                [MemoryMapperIds.AOROM] = (cartridge, id) => new AxROM(cartridge, id),
                [MemoryMapperIds.GNROM] = (cartridge, id) => new GNROM(cartridge, id),
            };
        }

        private bool WasMapperInitialized { get; set; }

        public MirroringMode MirroringMode { get; set; }

        public byte[] SRAM { get; set; }

        /// <summary>
        /// Gets or sets the size of the PRG-RAM at $6000-$7FFF (all banks), 0 if there is none. SRAM is at least 8KB long either way.
        /// </summary>
        public int ProgramRAMSize { get; set; } = 0x2000;

        /// <summary>
        /// Gets or sets whether the PRG-RAM is battery-backed (iNES header flag 6 bit 1), so it survives power-off.
        /// </summary>
        public bool HasBattery { get; set; }

        /// <summary>
        /// Gets or sets where battery-backed PRG-RAM is kept between sessions (null: it isn't kept).
        /// </summary>
        public IBatteryStorage? BatteryStorage { get; set; }

        /// <summary>
        /// Gets or sets the key the save is kept under in <see cref="BatteryStorage"/> (for files, the .sav path).
        /// </summary>
        public string? BatteryKey { get; set; }

        // The PRG-RAM as last loaded or saved, so saving can skip writes when nothing changed.
        private byte[]? lastSavedBatteryRAM;

        private int BatteryRAMSize => Math.Min(this.ProgramRAMSize > 0 ? this.ProgramRAMSize : 0x2000, this.SRAM.Length);

        private bool KeepsBatteryRAM => this.HasBattery && this.BatteryStorage != null && this.BatteryKey != null;

        /// <summary>
        /// Uses <paramref name="storage"/> to keep battery-backed PRG-RAM under <paramref name="key"/>, and loads what it has.
        /// </summary>
        public void UseBatteryStorage(IBatteryStorage storage, string key)
        {
            this.BatteryStorage = storage;
            this.BatteryKey = key;
            this.LoadBatteryRAM();
        }

        /// <summary>
        /// Loads battery-backed PRG-RAM from <see cref="BatteryStorage"/>, if the cartridge has a battery and a save exists.
        /// </summary>
        public void LoadBatteryRAM()
        {
            if (!this.KeepsBatteryRAM)
            {
                return;
            }

            try
            {
                var data = this.BatteryStorage!.Load(this.BatteryKey!);
                if (data != null)
                {
                    Array.Copy(data, this.SRAM, Math.Min(data.Length, this.BatteryRAMSize));
                }
            }
            catch (Exception ex)
            {
                Log.Warning("Unable to load battery RAM {key}: {message}", this.BatteryKey, ex.Message);
            }

            this.lastSavedBatteryRAM = this.SRAM.AsSpan(0, this.BatteryRAMSize).ToArray();
        }

        /// <summary>
        /// Saves battery-backed PRG-RAM to <see cref="BatteryStorage"/> if it changed since it was last loaded or saved.
        /// </summary>
        /// <returns>True if it was saved.</returns>
        public bool SaveBatteryRAM()
        {
            if (!this.KeepsBatteryRAM)
            {
                return false;
            }

            var current = this.SRAM.AsSpan(0, this.BatteryRAMSize);
            if (this.lastSavedBatteryRAM != null && current.SequenceEqual(this.lastSavedBatteryRAM))
            {
                return false;
            }

            try
            {
                this.BatteryStorage!.Save(this.BatteryKey!, current);
                this.lastSavedBatteryRAM = current.ToArray();
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning("Unable to save battery RAM {key}: {message}", this.BatteryKey, ex.Message);
                return false;
            }
        }

        public byte[] Trainer { get; set; }

        public string Crc32 { get; set; }

        public IList<byte[]> ProgramRAMBanks { get; set; }
        public IList<byte[]> ProgramROMBanks { get; set; }
        public IList<byte[]> CharacterRomBanks { get; set; }

        public MemoryMapperIds MapperId { get; private set; } = MemoryMapperIds.UNKNOWN;
        public IMemoryManagementController Mapper { get; set; }

        public void InitializeMapper(MemoryMapperIds memoryMapperId)
        {
            if (this.WasMapperInitialized)
            {
                throw new InvalidOperationException("Cannot initialize a cartridge's mapper twice.");
            }

            if (Constants.Mappers.TryGetValue(memoryMapperId, out var createMapper))
            {
                this.Mapper = createMapper(this, memoryMapperId);
                this.WasMapperInitialized = true;

                this.MapperId = memoryMapperId;

                // TODO: Logging, log what mapper, the name, etc, was used...
            }
            else
            {
                throw new NotImplementedException($"Required Mapper ({memoryMapperId}) has not been implemented yet.");
            }
        }
    }
}
