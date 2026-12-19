using MICE.Common.Interfaces;
using MICE.Common.SaveStates;
using MICE.Nintendo.Loaders;
using MICE.PPU.RicohRP2C02.Components;
using System;
using System.Linq;
using System.Runtime.CompilerServices;

namespace MICE.Nintendo.Mappers
{
    [Mapper(MemoryMapperIds.NROM)]
    public class NROM : BaseMapper
    {
        protected Nametable nametable2000;
        protected Nametable nametable2400;
        protected Nametable nametable2800;
        protected Nametable nametable2C00;

        protected byte[] programROMFirstBank;
        protected byte[] programROMLastBank;

        protected byte[] SRAM;

        /// <summary>
        /// The 8KB of CHR memory currently mapped at PPU $0000-$1FFF.
        /// </summary>
        protected byte[] characterBank;

        /// <summary>
        /// Gets a value indicating whether the cart has CHR-RAM (writable) instead of CHR-ROM.
        /// </summary>
        protected bool isCharacterRAM;

        public NROM(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.NROM)
            : base(id.ToString(), cartridge)
        {
            // Carts without CHR-ROM have 8KB of CHR-RAM instead.
            if (!this.cartridge.CharacterRomBanks.Any())
            {
                this.cartridge.CharacterRomBanks.Add(new byte[0x2000]);
                this.isCharacterRAM = true;
            }

            this.characterBank = this.cartridge.CharacterRomBanks[0];

            // With a single 16KB PRG-ROM bank, $C000-$FFFF mirrors $8000-$BFFF.
            this.programROMFirstBank = this.cartridge.ProgramROMBanks[0];
            this.programROMLastBank = this.cartridge.ProgramROMBanks.Last();

            this.SRAM = this.cartridge.SRAM;
            this.hasProgramRAM = this.cartridge.ProgramRAMSize > 0;
        }

        /// <summary>
        /// Gets a value indicating whether the cart has PRG-RAM at $6000-$7FFF.
        /// </summary>
        protected readonly bool hasProgramRAM;

        public override void AddMemorySegment(IMemorySegment memorySegment)
        {
            // PRG-ROM, SRAM and CHR are set up in the constructor, only the nametables need mapping here.
            if (MemoryRanges.Nametables.IsInRange(memorySegment.Range))
            {
                this.MapNametable(memorySegment);
            }
        }

        private void MapNametable(IMemorySegment memorySegment)
        {
            var nametable = (memorySegment as Nametable);
            if (nametable == null)
            {
                throw new InvalidOperationException("NROM was given a non-Nametable memory segment in the range of a Nametable to map: " + memorySegment);
            }

            if (this.cartridge.MirroringMode == MirroringMode.SingleScreen)
            {
                this.nametable2000 = nametable;
                this.nametable2400 = nametable;
                this.nametable2800 = nametable;
                this.nametable2C00 = nametable;
            }
            else if (this.cartridge.MirroringMode == MirroringMode.Horizontal)
            {
                switch (nametable.Range.Min)
                {
                    case 0x2000:
                        this.nametable2000 = nametable;
                        break;
                    case 0x2400:
                        this.nametable2400 = this.nametable2000;
                        break;
                    case 0x2800:
                        this.nametable2800 = nametable;
                        break;
                    case 0x2C00:
                        this.nametable2C00 = this.nametable2800;
                        break;
                }
            }
            else if (this.cartridge.MirroringMode == MirroringMode.Vertical)
            {
                switch (nametable.Range.Min)
                {
                    case 0x2000:
                        this.nametable2000 = nametable;
                        break;
                    case 0x2800:
                        this.nametable2800 = this.nametable2000;
                        break;
                    case 0x2400:
                        this.nametable2400 = nametable;
                        break;
                    case 0x2C00:
                        this.nametable2C00 = this.nametable2400;
                        break;
                }
            }
            else
            {
                // Four-screen: every nametable is its own memory.
                switch (nametable.Range.Min)
                {
                    case 0x2000:
                        this.nametable2000 = nametable;
                        break;
                    case 0x2400:
                        this.nametable2400 = nametable;
                        break;
                    case 0x2800:
                        this.nametable2800 = nametable;
                        break;
                    case 0x2C00:
                        this.nametable2C00 = nametable;
                        break;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Nametable GetNametable(int index)
        {
            switch ((index >> 10) & 0x03)
            {
                case 0: return this.nametable2000;
                case 1: return this.nametable2400;
                case 2: return this.nametable2800;
                default: return this.nametable2C00;
            }
        }

        /// <summary>
        /// Reads a ushort from a Cartridge's addressable memory space.
        /// The NROM has mirrored PRG-ROM data if only one PRG-ROM bank.
        /// </summary>
        /// <param name="index">The index to read from.</param>
        /// <returns>The data that was read.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
            if (index >= 0xC000)
            {
                return this.programROMLastBank[index - 0xC000];
            }

            if (index >= 0x8000)
            {
                return this.programROMFirstBank[index - 0x8000];
            }

            if (index >= 0x6000)
            {
                // Without PRG-RAM (a NES 2.0 header can say so), nothing drives the data bus.
                return this.hasProgramRAM ? this.SRAM[index - 0x6000] : this.ReadOpenBus();
            }

            if (index < 0x2000)
            {
                return this.characterBank[index];
            }

            if (index < 0x3000)
            {
                return this.GetNametable(index).Data[index & 0x03FF];
            }

            return 0x00;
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
                this.GetNametable(index).Data[index & 0x03FF] = value;
            }
            else if (index >= 0x6000 && index < 0x8000 && this.hasProgramRAM)
            {
                this.SRAM[index - 0x6000] = value;
            }

            // $8000-$FFFF is PRG-ROM: NROM ignores writes there, mappers that switch banks override this.
        }

        /// <summary>
        /// Writes the selected banks (CNROM, UNROM and GNROM switch them), CHR-RAM and the nametables' RAM.
        /// </summary>
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.Write(IndexOfBank(this.cartridge.ProgramROMBanks, this.programROMFirstBank));
            writer.Write(IndexOfBank(this.cartridge.ProgramROMBanks, this.programROMLastBank));
            writer.Write(IndexOfBank(this.cartridge.CharacterRomBanks, this.characterBank));

            if (this.isCharacterRAM)
            {
                writer.WriteBytes(this.characterBank);
            }

            // Mirrored nametables share one segment, so the same 1KB is simply written (and read back) twice.
            for (int i = 0; i < 4; i++)
            {
                writer.WriteBytes(this.GetNametable(i << 10).Data.AsSpan(0, 0x400));
            }
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.programROMFirstBank = BankAt(this.cartridge.ProgramROMBanks, reader.ReadInt32());
            this.programROMLastBank = BankAt(this.cartridge.ProgramROMBanks, reader.ReadInt32());
            this.characterBank = BankAt(this.cartridge.CharacterRomBanks, reader.ReadInt32());

            if (this.isCharacterRAM)
            {
                reader.ReadBytes(this.characterBank);
            }

            for (int i = 0; i < 4; i++)
            {
                reader.ReadBytes(this.GetNametable(i << 10).Data.AsSpan(0, 0x400));
            }
        }

        public override void CopyBytes(ushort startAddress, Span<byte> destination, int destinationIndex, int length) => throw new NotImplementedException();
        public override void Write(int index, ushort value) => throw new NotImplementedException();
    }
}
