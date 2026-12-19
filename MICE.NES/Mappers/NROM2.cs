using MICE.Common.Interfaces;
using MICE.Common.SaveStates;
using MICE.Nintendo.Loaders;
using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

namespace MICE.Nintendo.Mappers
{
    [Mapper(MemoryMapperIds.NROM2)]
    public class NROM2 : BaseMapper
    {
        private byte[] memory = new byte[0x10000];
        private byte[] characterBank;
        private bool isCharacterRAM;
        public Memory<byte> AllMemory { get; }

        private readonly MemoryHandle memoryHandle;

        public Memory<byte> ExpansionROM { get; }
        public Memory<byte> SRAM { get; private set; }
        public Memory<byte> ProgramROMLowerBank { get; private set; }
        public Memory<byte> ProgramROMUpperBank { get; private set; }

        public NROM2(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.NROM2)
            : base(id.ToString(), cartridge)
        {
            this.AllMemory = new Memory<byte>(this.memory);
            this.memoryHandle = this.AllMemory.Pin();
            this.SRAM = MemoryRanges.SRAM.SliceRange(this.AllMemory);
            this.ExpansionROM = MemoryRanges.ExpansionROM.SliceRange(this.AllMemory);
            this.ProgramROMLowerBank = MemoryRanges.ProgramROMLowerBank.SliceRange(this.AllMemory);
            this.ProgramROMUpperBank = MemoryRanges.ProgramROMUpperBank.SliceRange(this.AllMemory);

            this.CopyCartridgeToLocal();

            // this.DumpMemoryBanks();
        }

        private void DumpMemoryBanks()
        {
            var path = @"c:\dumps\";
            Directory.CreateDirectory(path);

            File.WriteAllBytes(Path.Combine(path, "allMemory.hex"), this.AllMemory.ToArray());
            File.WriteAllBytes(Path.Combine(path, "sram.hex"), this.SRAM.ToArray());
            File.WriteAllBytes(Path.Combine(path, "expansion.hex"), this.ExpansionROM.ToArray());
            File.WriteAllBytes(Path.Combine(path, "progromlow.hex"), this.ProgramROMLowerBank.ToArray());
            File.WriteAllBytes(Path.Combine(path, "progromup.hex"), this.ProgramROMUpperBank.ToArray());
        }

        private void CopyCartridgeToLocal()
        {
            // Carts without CHR-ROM have 8KB of CHR-RAM instead.
            if (this.cartridge.CharacterRomBanks.Count == 0)
            {
                this.cartridge.CharacterRomBanks.Add(new byte[0x2000]);
                this.isCharacterRAM = true;
            }

            this.characterBank = this.cartridge.CharacterRomBanks[0];

            if (this.cartridge.SRAM != null)
            {
                this.cartridge.SRAM.CopyTo(this.SRAM);
            }

            this.cartridge.ProgramROMBanks.First().CopyTo(this.ProgramROMLowerBank);
            this.cartridge.ProgramROMBanks.Last().CopyTo(this.ProgramROMUpperBank);
        }

        public override void AddMemorySegment(IMemorySegment memorySegment)
        {
        }

        /// <summary>
        /// Reads a ushort from a Cartridge's addressable memory space.
        /// The NROM has mirrored PRG-ROM data if only one PRG-ROM bank.
        /// </summary>
        /// <param name="index">The index to read from.</param>
        /// <returns>The data that was read.</returns>
        public override ushort ReadShort(int index) => (ushort)(this.ReadByte(index + 1) << 8 | this.ReadByte(index));

        /// <summary>
        /// Reads a byte from a Cartridge's addressable memory space.
        /// The NROM has mirrored PRG-ROM data if only one PRG-ROM bank.
        /// </summary>
        /// <param name="index">The index to read from.</param>
        /// <returns>The data that was read.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override byte ReadByte(int index)
        {
            if (index < 0x2000)
            {
                return this.characterBank[index];
            }

            if (index < 0x3000)
            {
                return this.memory[this.GetNametableAddress(index)];
            }

            return this.memory[index];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override void Write(int index, byte value)
        {
            if (index < 0x2000)
            {
                // Only CHR-RAM is writable; writes to CHR-ROM are ignored.
                if (this.isCharacterRAM)
                {
                    this.characterBank[index] = value;
                }
            }
            else if (index < 0x3000)
            {
                this.memory[this.GetNametableAddress(index)] = value;
            }
            else if (index < 0x8000)
            {
                this.memory[index] = value;
            }

            // $8000-$FFFF is PRG-ROM, writes are ignored.
        }

        /// <summary>
        /// Maps a nametable address ($2000-$2FFF) onto the 2KB of console VRAM (stored at $2000-$27FF here),
        /// following the cartridge's mirroring mode.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int GetNametableAddress(int index)
        {
            var table = this.cartridge.MirroringMode switch
            {
                MirroringMode.Vertical => (index >> 10) & 1,
                MirroringMode.Horizontal => (index >> 11) & 1,
                MirroringMode.SingleScreen => 0,
                _ => (index >> 10) & 3,
            };

            return 0x2000 + (table * 0x400) + (index & 0x3FF);
        }

        /// <summary>
        /// Writes CHR-RAM and the RAM this mapper keeps in its own address space: the nametables ($2000-$2FFF) and
        /// $4000-$7FFF (its copy of PRG-RAM).
        /// </summary>
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            if (this.isCharacterRAM)
            {
                writer.WriteBytes(this.characterBank);
            }

            writer.WriteBytes(this.memory.AsSpan(0x2000, 0x1000));
            writer.WriteBytes(this.memory.AsSpan(0x4000, 0x4000));
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            if (this.isCharacterRAM)
            {
                reader.ReadBytes(this.characterBank);
            }

            reader.ReadBytes(this.memory.AsSpan(0x2000, 0x1000));
            reader.ReadBytes(this.memory.AsSpan(0x4000, 0x4000));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override void CopyBytes(ushort startAddress, Span<byte> destination, int destinationIndex, int length) => throw new NotImplementedException();
        public override void Write(int index, ushort value) => throw new NotImplementedException();
    }
}
