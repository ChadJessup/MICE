using MICE.Common.Interfaces;
using MICE.Common.SaveStates;
using MICE.Nintendo.Loaders;
using System;
using System.Linq;
using System.Runtime.CompilerServices;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/AxROM
    // One register at $8000-$FFFF: bits 0-3 select the 32KB PRG-ROM bank at $8000, bit 4 which 1KB page of the console's
    // nametable RAM every nametable shows (single-screen mirroring, switched at runtime). CHR is 8KB of RAM, no PRG-RAM.
    // AOROM/ANROM boards (Battletoads, most AxROM games) have no bus conflicts; AMROM does, but isn't told apart here.
    [Mapper(MemoryMapperIds.AOROM)]
    public class AxROM : BaseMapper
    {
        // The console's 2KB of nametable RAM: AxROM shows one 1KB page of it in all four nametables.
        private readonly byte[] nametableRAM = new byte[0x800];

        // The 8KB of CHR memory at PPU $0000-$1FFF.
        private readonly byte[] characterMemory;
        private readonly bool isCharacterRAM;

        // The 32KB PRG-ROM bank at $8000-$FFFF, as its two 16KB halves.
        private byte[] programROMBank8000;
        private byte[] programROMBankC000;

        // Offset of the nametable page in nametableRAM: 0 or 0x400.
        private int nametablePage;

        public AxROM(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.AOROM)
            : base(id.ToString(), cartridge)
        {
            // AxROM boards have CHR-RAM; a ROM image that has CHR-ROM anyway gets it read-only.
            if (!this.cartridge.CharacterRomBanks.Any())
            {
                this.cartridge.CharacterRomBanks.Add(new byte[0x2000]);
                this.isCharacterRAM = true;
            }

            this.characterMemory = this.cartridge.CharacterRomBanks[0];

            // Power-on bank is unspecified on hardware; start at bank 0, nametable page 0.
            this.programROMBank8000 = this.cartridge.ProgramROMBanks[0];
            this.programROMBankC000 = this.cartridge.ProgramROMBanks[1 % this.cartridge.ProgramROMBanks.Count];
            this.SelectBank(0);
        }

        public override void AddMemorySegment(IMemorySegment memorySegment)
        {
            // PRG-ROM, CHR and nametable RAM are handled inside the mapper.
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override ushort ReadShort(int index) => (ushort)(this.ReadByte(index + 1) << 8 | this.ReadByte(index));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override byte ReadByte(int address)
        {
            if (address >= 0xC000)
            {
                return this.programROMBankC000[address - 0xC000];
            }

            if (address >= 0x8000)
            {
                return this.programROMBank8000[address - 0x8000];
            }

            if (address >= 0x6000)
            {
                // No PRG-RAM: nothing drives the data bus.
                return this.ReadOpenBus();
            }

            if (address < 0x2000)
            {
                return this.characterMemory[address];
            }

            if (address < 0x3000)
            {
                return this.nametableRAM[this.nametablePage + (address & 0x03FF)];
            }

            return 0x00;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override void Write(int address, byte value)
        {
            if (address >= 0x8000)
            {
                this.SelectBank(value);
            }
            else if (address < 0x2000)
            {
                // Only CHR-RAM is writable; writes to CHR-ROM are ignored.
                if (this.isCharacterRAM)
                {
                    this.characterMemory[address] = value;
                }
            }
            else if (address < 0x3000)
            {
                this.nametableRAM[this.nametablePage + (address & 0x03FF)] = value;
            }

            // $6000-$7FFF: no PRG-RAM, writes go nowhere.
        }

        public override void Write(int index, ushort value)
        {
            this.Write(index, (byte)(value & 0xFF));
            this.Write(index + 1, (byte)(value >> 8));
        }

        public override void CopyBytes(ushort startAddress, Span<byte> destination, int destinationIndex, int length)
        {
            for (var i = 0; i < length; i++)
            {
                destination[destinationIndex + i] = this.ReadByte(startAddress + i);
            }
        }

        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.Write(IndexOfBank(this.cartridge.ProgramROMBanks, this.programROMBank8000));
            writer.Write(IndexOfBank(this.cartridge.ProgramROMBanks, this.programROMBankC000));
            writer.Write(this.nametablePage);
            writer.WriteBytes(this.nametableRAM);
            if (this.isCharacterRAM)
            {
                writer.WriteBytes(this.characterMemory);
            }
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.programROMBank8000 = BankAt(this.cartridge.ProgramROMBanks, reader.ReadInt32());
            this.programROMBankC000 = BankAt(this.cartridge.ProgramROMBanks, reader.ReadInt32());
            this.nametablePage = reader.ReadInt32();
            reader.ReadBytes(this.nametableRAM);
            if (this.isCharacterRAM)
            {
                reader.ReadBytes(this.characterMemory);
            }
        }

        private void SelectBank(byte value)
        {
            // PRG-ROM is stored in 16KB banks: a 32KB bank is two of them.
            var programBanks = this.cartridge.ProgramROMBanks;
            var bank32 = (value & 0x0F) * 2;
            this.programROMBank8000 = programBanks[bank32 % programBanks.Count];
            this.programROMBankC000 = programBanks[(bank32 + 1) % programBanks.Count];

            this.nametablePage = (value & 0x10) != 0 ? 0x400 : 0;
        }
    }
}
