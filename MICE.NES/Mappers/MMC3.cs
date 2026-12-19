using MICE.Common.Interfaces;
using MICE.Common.SaveStates;
using MICE.Nintendo.Loaders;
using System;
using System.Linq;
using System.Runtime.CompilerServices;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/MMC3
    // 8KB PRG banks, 1KB/2KB CHR banks, switchable mirroring, PRG-RAM, and a scanline counter clocked by PPU A12 that can
    // raise an IRQ. The counter follows the newer (Sharp) MMC3: with a latch of 0 it raises an IRQ on every clock.
    [Mapper(MemoryMapperIds.MMC3)]
    public class MMC3 : BaseMapper
    {
        private const int ProgramBankSize = 0x2000;
        private const int CharacterBankSize = 0x400;

        /// <summary>
        /// The counter only clocks on an A12 rise after A12 was low for a while (the MMC3 filters out the short low
        /// stretches between pattern fetches by counting M2 edges); about 3 CPU cycles, in PPU dots.
        /// </summary>
        private const int A12LowDotsToClock = 10;

        private readonly byte[] programROM;
        private readonly int programBankCount;

        private readonly byte[] characterMemory;
        private readonly int characterBankCount;
        private readonly bool isCharacterRAM;

        // 2KB of console nametable RAM, or 4KB with the cartridge's own RAM on four-screen boards.
        private readonly byte[] nametableRAM;
        private readonly bool isFourScreen;
        private bool isHorizontalMirroring;

        private readonly byte[] programRAM;
        private readonly bool hasProgramRAM;
        private bool isProgramRAMEnabled = true;
        private bool isProgramRAMWriteProtected;

        // R0-R7, the bank select register and the offsets they produce.
        private readonly int[] bankRegisters = new int[8];
        private int bankSelect;
        private readonly int[] programOffsets = new int[4];
        protected readonly int[] characterOffsets = new int[8];

        // Scanline counter.
        private byte irqLatch;
        private byte irqCounter;
        private bool isIRQReloadPending;
        private bool isIRQEnabled;
        private long a12LowSinceDot = long.MinValue / 2;

        public MMC3(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.MMC3)
            : base(id.ToString(), cartridge)
        {
            this.programROM = this.cartridge.ProgramROMBanks.SelectMany(bank => bank).ToArray();
            this.programBankCount = Math.Max(1, this.programROM.Length / ProgramBankSize);

            if (!this.cartridge.CharacterRomBanks.Any())
            {
                this.cartridge.CharacterRomBanks.Add(new byte[0x2000]);
                this.isCharacterRAM = true;
            }

            this.characterMemory = this.cartridge.CharacterRomBanks.SelectMany(bank => bank).ToArray();
            this.characterBankCount = Math.Max(1, this.characterMemory.Length / CharacterBankSize);

            this.isFourScreen = this.cartridge.MirroringMode == MirroringMode.FourScreen;
            this.nametableRAM = new byte[this.isFourScreen ? 0x1000 : 0x800];
            this.isHorizontalMirroring = this.cartridge.MirroringMode == MirroringMode.Horizontal;

            this.programRAM = this.cartridge.SRAM;
            this.hasProgramRAM = this.cartridge.ProgramRAMSize > 0;

            this.UpdateBanks();
        }

        public override bool WatchesPPUA12 => true;

        public override void AddMemorySegment(IMemorySegment memorySegment)
        {
            // All banks, PRG-RAM and nametable RAM are handled inside the mapper.
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override ushort ReadShort(int index) => (ushort)(this.ReadByte(index + 1) << 8 | this.ReadByte(index));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override byte ReadByte(int address)
        {
            if (address >= 0x8000)
            {
                return this.programROM[this.programOffsets[(address >> 13) & 0x03] + (address & 0x1FFF)];
            }

            if (address >= 0x6000)
            {
                // With PRG-RAM disabled (or absent) nothing drives the data bus.
                return this.isProgramRAMEnabled && this.hasProgramRAM ? this.programRAM[address - 0x6000] : this.ReadOpenBus();
            }

            if (address < 0x2000)
            {
                return this.characterMemory[this.characterOffsets[address >> 10] + (address & 0x03FF)];
            }

            if (address < 0x3000)
            {
                return this.nametableRAM[this.GetNametableAddress(address)];
            }

            return 0x00;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override void Write(int address, byte value)
        {
            if (address >= 0x8000)
            {
                this.WriteRegister(address, value);
            }
            else if (address >= 0x6000)
            {
                if (this.isProgramRAMEnabled && !this.isProgramRAMWriteProtected && this.hasProgramRAM)
                {
                    this.programRAM[address - 0x6000] = value;
                }
            }
            else if (address < 0x2000)
            {
                // Only CHR-RAM is writable; writes to CHR-ROM are ignored.
                if (this.isCharacterRAM)
                {
                    this.characterMemory[this.characterOffsets[address >> 10] + (address & 0x03FF)] = value;
                }
            }
            else if (address < 0x3000)
            {
                this.nametableRAM[this.GetNametableAddress(address)] = value;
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

        /// <summary>
        /// Writes MMC3's bank registers and the offsets they give, mirroring, PRG-RAM protection, the scanline counter,
        /// nametable RAM and CHR-RAM.
        /// </summary>
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.Write(this.isHorizontalMirroring);
            writer.Write(this.isProgramRAMEnabled);
            writer.Write(this.isProgramRAMWriteProtected);
            writer.WriteInts(this.bankRegisters);
            writer.Write(this.bankSelect);
            writer.WriteInts(this.programOffsets);
            writer.WriteInts(this.characterOffsets);

            writer.Write(this.irqLatch);
            writer.Write(this.irqCounter);
            writer.Write(this.isIRQReloadPending);
            writer.Write(this.isIRQEnabled);
            writer.Write(this.a12LowSinceDot);

            writer.WriteBytes(this.nametableRAM);
            if (this.isCharacterRAM)
            {
                writer.WriteBytes(this.characterMemory);
            }
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.isHorizontalMirroring = reader.ReadBool();
            this.isProgramRAMEnabled = reader.ReadBool();
            this.isProgramRAMWriteProtected = reader.ReadBool();
            reader.ReadInts(this.bankRegisters);
            this.bankSelect = reader.ReadInt32();
            reader.ReadInts(this.programOffsets);
            reader.ReadInts(this.characterOffsets);

            this.irqLatch = reader.ReadByte();
            this.irqCounter = reader.ReadByte();
            this.isIRQReloadPending = reader.ReadBool();
            this.isIRQEnabled = reader.ReadBool();
            this.a12LowSinceDot = reader.ReadInt64();

            reader.ReadBytes(this.nametableRAM);
            if (this.isCharacterRAM)
            {
                reader.ReadBytes(this.characterMemory);
            }
        }

        /// <summary>
        /// Counts PPU A12 rises: a rise after A12 was low for long enough clocks the scanline counter.
        /// </summary>
        public override void OnPPUA12Changed(bool isHigh)
        {
            var dot = this.PPUDot?.Invoke() ?? 0;

            if (!isHigh)
            {
                this.a12LowSinceDot = dot;
                return;
            }

            if (dot - this.a12LowSinceDot > A12LowDotsToClock)
            {
                this.ClockIRQCounter();
            }
        }

        private void ClockIRQCounter()
        {
            if (this.irqCounter == 0 || this.isIRQReloadPending)
            {
                this.irqCounter = this.irqLatch;
                this.isIRQReloadPending = false;
            }
            else
            {
                this.irqCounter--;
            }

            if (this.irqCounter == 0 && this.isIRQEnabled)
            {
                this.IRQLine = true;
            }
        }

        private void WriteRegister(int address, byte value)
        {
            var isOdd = (address & 1) != 0;

            switch (address & 0xE000)
            {
                case 0x8000:
                    if (isOdd)
                    {
                        // Bank data: R6 and R7 only have 6 bits, R0 and R1 ignore their low bit.
                        var register = this.bankSelect & 0x07;
                        this.bankRegisters[register] = register switch
                        {
                            0 or 1 => value & 0xFE,
                            6 or 7 => value & 0x3F,
                            _ => value,
                        };
                    }
                    else
                    {
                        this.bankSelect = value;
                    }

                    this.UpdateBanks();
                    break;

                case 0xA000:
                    if (isOdd)
                    {
                        this.isProgramRAMEnabled = (value & 0x80) != 0;
                        this.isProgramRAMWriteProtected = (value & 0x40) != 0;
                    }
                    else
                    {
                        this.isHorizontalMirroring = (value & 0x01) != 0;
                    }

                    break;

                case 0xC000:
                    if (isOdd)
                    {
                        // The counter is reloaded from the latch on the next clock.
                        this.irqCounter = 0;
                        this.isIRQReloadPending = true;
                    }
                    else
                    {
                        this.irqLatch = value;
                    }

                    break;

                default:
                    if (isOdd)
                    {
                        this.isIRQEnabled = true;
                    }
                    else
                    {
                        // Disabling also acknowledges a pending IRQ.
                        this.isIRQEnabled = false;
                        this.IRQLine = false;
                    }

                    break;
            }
        }

        protected virtual void UpdateBanks()
        {
            // PRG: $A000 is always R7 and $E000 the last bank; bit 6 swaps $8000 (R6) with $C000 (second-to-last bank).
            var secondToLast = this.programBankCount - 2;
            var isProgramSwapped = (this.bankSelect & 0x40) != 0;
            this.programOffsets[0] = this.ProgramOffset(isProgramSwapped ? secondToLast : this.bankRegisters[6]);
            this.programOffsets[1] = this.ProgramOffset(this.bankRegisters[7]);
            this.programOffsets[2] = this.ProgramOffset(isProgramSwapped ? this.bankRegisters[6] : secondToLast);
            this.programOffsets[3] = this.ProgramOffset(this.programBankCount - 1);

            // CHR: R0/R1 are 2KB banks and R2-R5 1KB banks; bit 7 swaps the $0000 and $1000 halves.
            var swap = (this.bankSelect & 0x80) != 0 ? 4 : 0;
            this.characterOffsets[0 ^ swap] = this.CharacterOffset(this.bankRegisters[0]);
            this.characterOffsets[1 ^ swap] = this.CharacterOffset(this.bankRegisters[0] + 1);
            this.characterOffsets[2 ^ swap] = this.CharacterOffset(this.bankRegisters[1]);
            this.characterOffsets[3 ^ swap] = this.CharacterOffset(this.bankRegisters[1] + 1);
            this.characterOffsets[4 ^ swap] = this.CharacterOffset(this.bankRegisters[2]);
            this.characterOffsets[5 ^ swap] = this.CharacterOffset(this.bankRegisters[3]);
            this.characterOffsets[6 ^ swap] = this.CharacterOffset(this.bankRegisters[4]);
            this.characterOffsets[7 ^ swap] = this.CharacterOffset(this.bankRegisters[5]);
        }

        private int ProgramOffset(int bank) => (((bank % this.programBankCount) + this.programBankCount) % this.programBankCount) * ProgramBankSize;

        protected int CharacterOffset(int bank) => (bank % this.characterBankCount) * CharacterBankSize;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int GetNametableAddress(int address)
        {
            if (this.isFourScreen)
            {
                return address & 0x0FFF;
            }

            var offset = address & 0x03FF;
            return this.isHorizontalMirroring
                ? ((address & 0x0800) >> 1) + offset
                : (address & 0x0400) + offset;
        }
    }
}
