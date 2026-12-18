using MICE.Common.Interfaces;
using MICE.Nintendo.Interfaces;
using MICE.Nintendo.Mappers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Serilog;
using System.Reflection;

namespace MICE.Nintendo.Loaders
{
    public class NESCartridge : ICartridge
    {
        private static class Constants
        {
            public static Dictionary<MemoryMapperIds, (Type Mapper, MapperAttribute Details)> Mappers { get; } = Assembly.GetExecutingAssembly().GetTypes()
                .Where(t => t.CustomAttributes.Any(ca => ca.AttributeType == typeof(MapperAttribute)))
                .Select(t => new { type = t, attr = t.GetCustomAttribute<MapperAttribute>() })
                .ToDictionary(t => t.attr.Id, t => (t.type, t.attr));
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
        /// Gets or sets the file battery-backed PRG-RAM is kept in between sessions (null: don't keep it).
        /// </summary>
        public string? BatteryFilePath { get; set; }

        // The PRG-RAM as last loaded or saved, so saving can skip writes when nothing changed.
        private byte[]? lastSavedBatteryRAM;

        private int BatteryRAMSize => Math.Min(this.ProgramRAMSize > 0 ? this.ProgramRAMSize : 0x2000, this.SRAM.Length);

        /// <summary>
        /// Loads battery-backed PRG-RAM from <see cref="BatteryFilePath"/>, if the cartridge has a battery and the file exists.
        /// </summary>
        public void LoadBatteryRAM()
        {
            if (!this.HasBattery || this.BatteryFilePath == null)
            {
                return;
            }

            try
            {
                if (File.Exists(this.BatteryFilePath))
                {
                    var data = File.ReadAllBytes(this.BatteryFilePath);
                    Array.Copy(data, this.SRAM, Math.Min(data.Length, this.BatteryRAMSize));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warning("Unable to load battery RAM from {path}: {message}", this.BatteryFilePath, ex.Message);
            }

            this.lastSavedBatteryRAM = this.SRAM.AsSpan(0, this.BatteryRAMSize).ToArray();
        }

        /// <summary>
        /// Writes battery-backed PRG-RAM to <see cref="BatteryFilePath"/> if it changed since it was last loaded or saved.
        /// The file is written to a temporary file first and then moved over, so a crash can't leave half a save.
        /// </summary>
        /// <returns>True if the file was written.</returns>
        public bool SaveBatteryRAM()
        {
            if (!this.HasBattery || this.BatteryFilePath == null)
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
                var temporaryPath = this.BatteryFilePath + ".tmp";
                File.WriteAllBytes(temporaryPath, current.ToArray());
                File.Move(temporaryPath, this.BatteryFilePath, overwrite: true);
                this.lastSavedBatteryRAM = current.ToArray();
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warning("Unable to save battery RAM to {path}: {message}", this.BatteryFilePath, ex.Message);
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

            if (Constants.Mappers.TryGetValue(memoryMapperId, out var mappedTuple))
            {
                this.Mapper = (IMemoryManagementController)Activator.CreateInstance(mappedTuple.Mapper, this, memoryMapperId);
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
