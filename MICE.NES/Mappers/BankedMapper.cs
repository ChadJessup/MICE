using MICE.Common.Interfaces;
using MICE.Common.SaveStates;
using MICE.Nintendo.Loaders;
using System;
using System.Linq;
using System.Runtime.CompilerServices;

namespace MICE.Nintendo.Mappers
{
    /// <summary>
    /// How the four nametables at PPU $2000-$2FFF map onto the console's 2KB of nametable RAM (CIRAM).
    /// </summary>
    public enum NametableMirroring
    {
        Vertical,
        Horizontal,
        ScreenA,
        ScreenB,
        FourScreen,
    }

    /// <summary>
    /// Base for mappers that switch memory in fixed-size windows: four 8KB PRG windows at $8000-$FFFF, one 8KB window at
    /// $6000-$7FFF (PRG-RAM, or PRG-ROM on some boards), eight 1KB CHR windows at PPU $0000-$1FFF and four 1KB nametable
    /// windows at PPU $2000-$2FFF. A mapper only decodes its registers and points the windows with the Select* methods.
    /// </summary>
    public abstract class BankedMapper : BaseMapper
    {
        protected const int ProgramBankSize = 0x2000;
        protected const int CharacterBankSize = 0x400;

        protected readonly byte[] programROM;
        protected readonly int programBankCount;

        protected readonly byte[] characterMemory;
        protected readonly int characterBankCount;
        protected readonly bool isCharacterRAM;

        // PRG-RAM at $6000-$7FFF (the cartridge's SRAM, so battery saves keep working).
        protected byte[] programRAM;
        protected bool hasProgramRAM;
        protected bool isProgramRAMEnabled = true;
        protected bool isProgramRAMWritable = true;

        // The 8KB window at $6000: RAM at programRAMOffset, or (if isROMAt6000) PRG-ROM at rom6000Offset.
        protected int programRAMOffset;
        protected bool isROMAt6000;
        protected int rom6000Offset;

        // Offsets into programROM of the four 8KB windows at $8000, $A000, $C000 and $E000.
        protected readonly int[] programOffsets = new int[4];

        // The eight 1KB CHR windows: which memory each shows, where in it, and whether writes land.
        protected readonly byte[][] characterSlots = new byte[8][];
        protected readonly int[] characterSlotOffsets = new int[8];
        protected readonly bool[] isCharacterSlotWritable = new bool[8];

        // The console's 2KB of nametable RAM, plus 2KB more on boards that have four-screen RAM.
        protected readonly byte[] nametableRAM = new byte[0x1000];

        // The four 1KB nametable windows, like the CHR windows.
        protected readonly byte[][] nametableSlots = new byte[4][];
        protected readonly int[] nametableSlotOffsets = new int[4];
        protected readonly bool[] isNametableSlotWritable = new bool[4];

        /// <param name="characterRAMSize">CHR-RAM size for boards without CHR-ROM.</param>
        protected BankedMapper(NESCartridge cartridge, MemoryMapperIds id, int characterRAMSize = 0x2000)
            : base(id.ToString(), cartridge)
        {
            this.programROM = this.cartridge.ProgramROMBanks.SelectMany(bank => bank).ToArray();
            this.programBankCount = Math.Max(1, this.programROM.Length / ProgramBankSize);

            if (!this.cartridge.CharacterRomBanks.Any())
            {
                for (int i = 0; i < Math.Max(1, characterRAMSize / 0x2000); i++)
                {
                    this.cartridge.CharacterRomBanks.Add(new byte[0x2000]);
                }

                this.isCharacterRAM = true;
            }

            this.characterMemory = this.cartridge.CharacterRomBanks.SelectMany(bank => bank).ToArray();
            this.characterBankCount = Math.Max(1, this.characterMemory.Length / CharacterBankSize);

            this.programRAM = this.cartridge.SRAM;
            this.hasProgramRAM = this.cartridge.ProgramRAMSize > 0;

            for (int i = 0; i < 4; i++)
            {
                this.SelectProgram8K(i, i - 4);
            }

            this.SelectCharacter8K(0);

            this.SetMirroring(this.cartridge.MirroringMode switch
            {
                MirroringMode.Vertical => NametableMirroring.Vertical,
                MirroringMode.FourScreen => NametableMirroring.FourScreen,
                _ => NametableMirroring.Horizontal,
            });
        }

        public override void AddMemorySegment(IMemorySegment memorySegment)
        {
            // All banks, PRG-RAM and nametable RAM are handled inside the mapper.
        }

        /// <summary>
        /// Handles a CPU write to $8000-$FFFF (where most mappers have their registers).
        /// </summary>
        protected abstract void WriteRegister(int address, byte value);

        /// <summary>
        /// Writes the banking state every banked mapper shares: the PRG, CHR and nametable windows, PRG-RAM control,
        /// nametable RAM and CHR-RAM. A mapper's own registers are written by its override, after these.
        /// </summary>
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.BeginSection("BankedMapper");

            // MMC5 can have PRG-RAM of its own instead of the cartridge's.
            var hasOwnProgramRAM = !ReferenceEquals(this.programRAM, this.cartridge.SRAM);
            writer.Write(hasOwnProgramRAM);
            if (hasOwnProgramRAM)
            {
                writer.WriteBytes(this.programRAM);
            }

            writer.Write(this.isProgramRAMEnabled);
            writer.Write(this.isProgramRAMWritable);
            writer.Write(this.programRAMOffset);
            writer.Write(this.isROMAt6000);
            writer.Write(this.rom6000Offset);
            writer.WriteInts(this.programOffsets);

            for (int i = 0; i < this.characterSlots.Length; i++)
            {
                writer.Write(this.GetSlotMemoryId(this.characterSlots[i]));
            }

            writer.WriteInts(this.characterSlotOffsets);
            writer.WriteBools(this.isCharacterSlotWritable);

            for (int i = 0; i < this.nametableSlots.Length; i++)
            {
                writer.Write(this.GetSlotMemoryId(this.nametableSlots[i]));
            }

            writer.WriteInts(this.nametableSlotOffsets);
            writer.WriteBools(this.isNametableSlotWritable);

            writer.WriteBytes(this.nametableRAM);
            if (this.isCharacterRAM)
            {
                writer.WriteBytes(this.characterMemory);
            }
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            reader.BeginSection("BankedMapper");

            var hasOwnProgramRAM = reader.ReadBool();
            if (hasOwnProgramRAM != !ReferenceEquals(this.programRAM, this.cartridge.SRAM))
            {
                throw new System.IO.InvalidDataException("Save state's PRG-RAM layout doesn't match this cartridge.");
            }

            if (hasOwnProgramRAM)
            {
                reader.ReadBytes(this.programRAM);
            }

            this.isProgramRAMEnabled = reader.ReadBool();
            this.isProgramRAMWritable = reader.ReadBool();
            this.programRAMOffset = reader.ReadInt32();
            this.isROMAt6000 = reader.ReadBool();
            this.rom6000Offset = reader.ReadInt32();
            reader.ReadInts(this.programOffsets);

            for (int i = 0; i < this.characterSlots.Length; i++)
            {
                this.characterSlots[i] = this.GetSlotMemory(reader.ReadByte());
            }

            reader.ReadInts(this.characterSlotOffsets);
            reader.ReadBools(this.isCharacterSlotWritable);

            for (int i = 0; i < this.nametableSlots.Length; i++)
            {
                this.nametableSlots[i] = this.GetSlotMemory(reader.ReadByte());
            }

            reader.ReadInts(this.nametableSlotOffsets);
            reader.ReadBools(this.isNametableSlotWritable);

            reader.ReadBytes(this.nametableRAM);
            if (this.isCharacterRAM)
            {
                reader.ReadBytes(this.characterMemory);
            }
        }

        // CHR and nametable windows show either CHR memory (0) or nametable RAM (1).
        private byte GetSlotMemoryId(byte[] memory)
            => ReferenceEquals(memory, this.characterMemory) ? (byte)0
                : ReferenceEquals(memory, this.nametableRAM) ? (byte)1
                : throw new InvalidOperationException("A CHR or nametable window shows memory save states don't know.");

        private byte[] GetSlotMemory(byte id) => id switch
        {
            0 => this.characterMemory,
            1 => this.nametableRAM,
            _ => throw new System.IO.InvalidDataException($"Save state has an unknown CHR/nametable window memory ({id})."),
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override ushort ReadShort(int index) => (ushort)(this.ReadByte(index + 1) << 8 | this.ReadByte(index));

        public override byte ReadByte(int address)
        {
            if (address >= 0x8000)
            {
                return this.ReadProgram(address);
            }

            if (address >= 0x4020)
            {
                return this.ReadLow(address);
            }

            if (address < 0x2000)
            {
                return this.ReadCharacter(address);
            }

            if (address < 0x3000)
            {
                return this.ReadNametable(address);
            }

            return 0x00;
        }

        public override void Write(int address, byte value)
        {
            if (address >= 0x8000)
            {
                this.WriteRegister(address, value);
            }
            else if (address >= 0x4020)
            {
                this.WriteLow(address, value);
            }
            else if (address < 0x2000)
            {
                this.WriteCharacter(address, value);
            }
            else if (address < 0x3000)
            {
                this.WriteNametable(address, value);
            }
        }

        public override void Write(int index, ushort value)
        {
            this.Write(index, (byte)value);
            this.Write(index + 1, (byte)(value >> 8));
        }

        public override void CopyBytes(ushort startAddress, Span<byte> destination, int destinationIndex, int length)
        {
            for (int i = 0; i < length; i++)
            {
                destination[destinationIndex + i] = this.ReadByte(startAddress + i);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected virtual byte ReadProgram(int address) => this.programROM[this.programOffsets[(address >> 13) & 0x03] + (address & 0x1FFF)];

        /// <summary>
        /// Reads $4020-$7FFF: by default PRG-RAM (or ROM) at $6000 and nothing below it.
        /// </summary>
        protected virtual byte ReadLow(int address)
        {
            if (address >= 0x6000)
            {
                if (this.isROMAt6000)
                {
                    return this.programROM[this.rom6000Offset + (address & 0x1FFF)];
                }

                if (this.hasProgramRAM && this.isProgramRAMEnabled)
                {
                    return this.programRAM[(this.programRAMOffset + (address & 0x1FFF)) % this.programRAM.Length];
                }
            }

            return this.ReadOpenBus();
        }

        /// <summary>
        /// Writes $4020-$7FFF: by default PRG-RAM at $6000 and nothing below it.
        /// </summary>
        protected virtual void WriteLow(int address, byte value) => this.WriteProgramRAM(address, value);

        protected void WriteProgramRAM(int address, byte value)
        {
            if (address >= 0x6000 && !this.isROMAt6000 && this.hasProgramRAM && this.isProgramRAMEnabled && this.isProgramRAMWritable)
            {
                this.programRAM[(this.programRAMOffset + (address & 0x1FFF)) % this.programRAM.Length] = value;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected virtual byte ReadCharacter(int address)
        {
            var slot = address >> 10;
            return this.characterSlots[slot][this.characterSlotOffsets[slot] + (address & 0x03FF)];
        }

        protected virtual void WriteCharacter(int address, byte value)
        {
            var slot = address >> 10;
            if (this.isCharacterSlotWritable[slot])
            {
                this.characterSlots[slot][this.characterSlotOffsets[slot] + (address & 0x03FF)] = value;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected virtual byte ReadNametable(int address)
        {
            var slot = (address >> 10) & 0x03;
            return this.nametableSlots[slot][this.nametableSlotOffsets[slot] + (address & 0x03FF)];
        }

        protected virtual void WriteNametable(int address, byte value)
        {
            var slot = (address >> 10) & 0x03;
            if (this.isNametableSlotWritable[slot])
            {
                this.nametableSlots[slot][this.nametableSlotOffsets[slot] + (address & 0x03FF)] = value;
            }
        }

        /// <summary>
        /// Wraps a bank number into the banks there are; negative numbers count back from the last bank (-1 is the last).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected static int WrapBank(int bank, int count) => ((bank % count) + count) % count;

        /// <summary>
        /// Points an 8KB PRG window (0: $8000, 1: $A000, 2: $C000, 3: $E000) at an 8KB PRG-ROM bank.
        /// </summary>
        protected void SelectProgram8K(int slot, int bank) => this.programOffsets[slot] = WrapBank(bank, this.programBankCount) * ProgramBankSize;

        /// <summary>
        /// Points a 16KB PRG window (0: $8000, 1: $C000) at a 16KB PRG-ROM bank.
        /// </summary>
        protected void SelectProgram16K(int slot, int bank)
        {
            var bank8K = WrapBank(bank, Math.Max(1, this.programBankCount / 2)) * 2;
            this.SelectProgram8K(slot * 2, bank8K);
            this.SelectProgram8K((slot * 2) + 1, bank8K + 1);
        }

        /// <summary>
        /// Points all of $8000-$FFFF at a 32KB PRG-ROM bank.
        /// </summary>
        protected void SelectProgram32K(int bank)
        {
            var bank8K = WrapBank(bank, Math.Max(1, this.programBankCount / 4)) * 4;
            for (int i = 0; i < 4; i++)
            {
                this.SelectProgram8K(i, bank8K + i);
            }
        }

        /// <summary>
        /// Points the $6000-$7FFF window at an 8KB PRG-ROM bank.
        /// </summary>
        protected void SelectProgramROMAt6000(int bank)
        {
            this.isROMAt6000 = true;
            this.rom6000Offset = WrapBank(bank, this.programBankCount) * ProgramBankSize;
        }

        /// <summary>
        /// Points the $6000-$7FFF window at an 8KB PRG-RAM bank.
        /// </summary>
        protected void SelectProgramRAMAt6000(int bank)
        {
            this.isROMAt6000 = false;
            this.programRAMOffset = WrapBank(bank, Math.Max(1, this.programRAM.Length / ProgramBankSize)) * ProgramBankSize;
        }

        /// <summary>
        /// Points a 1KB CHR window (0-7, for PPU $0000, $0400, ... $1C00) at a 1KB bank of CHR-ROM or CHR-RAM.
        /// </summary>
        protected void SelectCharacter1K(int slot, int bank)
        {
            this.characterSlots[slot] = this.characterMemory;
            this.characterSlotOffsets[slot] = WrapBank(bank, this.characterBankCount) * CharacterBankSize;
            this.isCharacterSlotWritable[slot] = this.isCharacterRAM;
        }

        protected void SelectCharacter2K(int slot, int bank)
        {
            this.SelectCharacter1K(slot * 2, bank * 2);
            this.SelectCharacter1K((slot * 2) + 1, (bank * 2) + 1);
        }

        protected void SelectCharacter4K(int slot, int bank)
        {
            for (int i = 0; i < 4; i++)
            {
                this.SelectCharacter1K((slot * 4) + i, (bank * 4) + i);
            }
        }

        protected void SelectCharacter8K(int bank)
        {
            for (int i = 0; i < 8; i++)
            {
                this.SelectCharacter1K(i, (bank * 8) + i);
            }
        }

        /// <summary>
        /// Points a 1KB CHR window at a 1KB page of the console's nametable RAM (Namco 163 can do this).
        /// </summary>
        protected void SelectCharacterToNametableRAM(int slot, int page)
        {
            this.characterSlots[slot] = this.nametableRAM;
            this.characterSlotOffsets[slot] = (page & 0x01) * 0x400;
            this.isCharacterSlotWritable[slot] = true;
        }

        /// <summary>
        /// Points a nametable window (0-3, for $2000, $2400, $2800, $2C00) at a 1KB page of nametable RAM.
        /// </summary>
        protected void SelectNametable(int slot, int page)
        {
            this.nametableSlots[slot] = this.nametableRAM;
            this.nametableSlotOffsets[slot] = (page & 0x03) * 0x400;
            this.isNametableSlotWritable[slot] = true;
        }

        /// <summary>
        /// Points a nametable window at a 1KB bank of CHR-ROM (Sunsoft-4 and Namco 163 can show CHR-ROM as nametables).
        /// </summary>
        protected void SelectNametableToCharacter(int slot, int bank)
        {
            this.nametableSlots[slot] = this.characterMemory;
            this.nametableSlotOffsets[slot] = WrapBank(bank, this.characterBankCount) * CharacterBankSize;
            this.isNametableSlotWritable[slot] = this.isCharacterRAM;
        }

        protected void SetMirroring(NametableMirroring mirroring)
        {
            switch (mirroring)
            {
                case NametableMirroring.Vertical:
                    this.SelectNametables(0, 1, 0, 1);
                    break;
                case NametableMirroring.Horizontal:
                    this.SelectNametables(0, 0, 1, 1);
                    break;
                case NametableMirroring.ScreenA:
                    this.SelectNametables(0, 0, 0, 0);
                    break;
                case NametableMirroring.ScreenB:
                    this.SelectNametables(1, 1, 1, 1);
                    break;
                default:
                    this.SelectNametables(0, 1, 2, 3);
                    break;
            }
        }

        protected void SelectNametables(int page0, int page1, int page2, int page3)
        {
            this.SelectNametable(0, page0);
            this.SelectNametable(1, page1);
            this.SelectNametable(2, page2);
            this.SelectNametable(3, page3);
        }

        /// <summary>
        /// The value a write lands as on boards with bus conflicts: the ROM drives the data bus at the same time, and the
        /// result is the AND of the two.
        /// </summary>
        protected byte WithBusConflict(int address, byte value) => (byte)(value & this.ReadProgram(address));
    }
}
