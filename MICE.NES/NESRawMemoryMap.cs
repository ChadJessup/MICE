using MICE.Common.Interfaces;
using MICE.Components.CPU;
using MICE.Components.Memory;
using MICE.Nintendo.Components;
using MICE.Nintendo.Handlers;
using MICE.Nintendo.Interfaces;
using MICE.PPU.RicohRP2C02;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Range = MICE.Common.Misc.Range;

namespace MICE.Nintendo
{
    /// <summary>
    /// As basic of a memory map as possible, with the existing API.
    /// Testing out speed over readability/maintainability.
    /// </summary>
    public class NESRawMemoryMap : IMemoryMap, IMemorySegment, IExternal
    {
        private static class MemoryRanges
        {
            // http://nesdev.com/NESDoc.pdf - Figure 2-3 CPU memory map
            public static Range ZeroPage = new Range(0x0000, 0x0FF);
            public static Range Stack = new Range(0x0100, 0x01FF);
            public static Range RAM = new Range(0x0200, 0x07FF);

            public static Range MirroredRAM = new Range(0x0800, 0x1FFF);

            public static Range RegisterRanges = new Range(0x2000, 0x401F);
            public static Range APURegisterRange = new Range(0x4000, 0x4017);

            // Expansion Memory @ 0x4020 - 0x5FFF

            public static Range SRAM = new Range(0x6000, 0x7FFF);

            public static Range ProgramRomLowerBank = new Range(0x8000, 0xBFFF);
            public static Range ProgramRomUpperBank = new Range(0xC000, 0xFFFF);

            public static Range Controller1 = new Range(0x4016, 0x4016);
            public static Range Controller2 = new Range(0x4017, 0x4017);
        }

        private static class PPURegisterAddresses
        {
            public const int PPUCTRL = 0x2000;
            public const int PPUMASK = 0x2001;
            public const int PPUSTATUS = 0x2002;
            public const int OAMADDR = 0x2003;
            public const int OAMDATA = 0x2004;
            public const int PPUSCROLL = 0x2005;
            public const int PPUADDR = 0x2006;
            public const int PPUDATA = 0x2007;

            public const int OAMDMA = 0x4014;

            public static Range MirroredRegisters = new Range(0x2008, 0x3FFF);
        }

        private static class APURegisterAddresses
        {
            public const ushort Pulse1TimerLow = 0x4002;
            public const ushort Pulse1TimerHigh = 0x4003;

            public const ushort Pulse2TimerLow = 0x4006;
            public const ushort Pulse2TimerHigh = 0x4007;

            public const ushort TriangleTimerLow = 0x400A;
            public const ushort TriangleTimerHigh = 0x400B;

            public const ushort DirectLoad = 0x4011;
            public const ushort ChannelStatus = 0x4015;
        }

        private byte[] memory = new byte[0x0800];
        public byte[] Data => this.memory;
        public Memory<byte> Memory => this.memory;

        private readonly PPURegisters ppuRegisters;
        private readonly InputHandler inputHandler;

        private INESInput Controller1;
        private INESInput Controller2;
        private IExternalHandler mapper;

        private readonly APU apu;

        /// <summary>
        /// The last value on the CPU data bus. Reads from addresses nothing drives return it ("open bus").
        /// </summary>
        private byte dataBus;

        public NESRawMemoryMap(PPURegisters ppuRegisters, InputHandler inputHandler, APU apu) : base()
        {
            this.ppuRegisters = ppuRegisters;
            this.inputHandler = inputHandler;
            this.apu = apu;

            this.inputHandler.ControllerChanged += this.OnControllerChanged;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte ReadByte(int index)
        {
            byte value;

            // Internal RAM, mirrored every 2KB up to $1FFF.
            if (index < 0x2000)
            {
                value = this.memory[index & 0x07FF];
            }
            else if (index >= 0x6000)
            {
                // Cartridge space ($6000-$FFFF): the most common read after RAM.
                value = this.mapper.ReadByte(index);
            }
            else if (index < 0x4000)
            {
                // PPU registers, mirrored every 8 bytes up to $3FFF.
                value = this.ReadPPURegister(index & 0x0007);
            }
            else
            {
                value = this.ReadIORegister(index);

                // $4015 is read inside the 2A03, so the external data bus keeps its old value.
                if (index == 0x4015)
                {
                    return value;
                }
            }

            this.dataBus = value;
            return value;
        }

        private byte ReadIORegister(int index)
        {
            switch (index)
            {
                case 0x4015:
                    return this.apu.ReadStatus(this.dataBus);
                case 0x4016:
                    // Controllers drive the low bits; the rest is open bus.
                    return (byte)((this.dataBus & 0xE0) | ((this.Controller1?.ReadByte(index) ?? 0) & 0x1F));
                case 0x4017:
                    return (byte)((this.dataBus & 0xE0) | ((this.Controller2?.ReadByte(index) ?? 0) & 0x1F));
                default:
                    // Write-only APU registers, $4014, and unused space up to $5FFF: open bus.
                    return this.dataBus;
            }
        }

        /// <summary>
        /// Reads RAM or cartridge memory without the side effects of a CPU read (for debuggers and test tools).
        /// </summary>
        public byte Peek(int index)
            => index < 0x2000 ? this.memory[index & 0x07FF]
            : index >= 0x6000 ? this.mapper.ReadByte(index)
            : (byte)0x00;

        private byte ReadPPURegister(int register)
        {
            switch (register)
            {
                case 0: return this.ppuRegisters.PPUCTRL.Read();
                case 1: return this.ppuRegisters.PPUMASK.Read();
                case 2: return this.ppuRegisters.PPUSTATUS.Read();
                case 3: return this.ppuRegisters.OAMADDR.Read();
                case 4: return this.ppuRegisters.OAMDATA.Read();
                // PPUSCROLL is write-only, so a read returns the PPU's I/O latch, which is what PPUCTRL reads return too.
                case 5: return this.ppuRegisters.PPUCTRL.Read();
                case 6: return this.ppuRegisters.PPUADDR.Read();
                default: return this.ppuRegisters.PPUDATA.Read();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ushort ReadShort(int index) => (ushort)(this.ReadByte(index + 1) << 8 | this.ReadByte(index));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(int index, byte value)
        {
            this.dataBus = value;

            // Internal RAM, mirrored every 2KB up to $1FFF.
            if (index < 0x2000)
            {
                this.memory[index & 0x07FF] = value;
            }
            else if (index >= 0x6000)
            {
                this.mapper.Write(index, value);
            }
            else if (index < 0x4000)
            {
                this.WritePPURegister(index & 0x0007, value);
            }
            else
            {
                this.WriteRegister(index, value);
            }
        }

        private void WritePPURegister(int register, byte value)
        {
            switch (register)
            {
                case 0: this.ppuRegisters.PPUCTRL.Write(value); break;
                case 1: this.ppuRegisters.PPUMASK.Write(value); break;
                // PPUSTATUS is read-only: a write only changes the I/O latch, never the status flags.
                case 2: this.ppuRegisters.PPUSTATUS.AfterWriteAction?.Invoke(null, value); break;
                case 3: this.ppuRegisters.OAMADDR.Write(value); break;
                case 4: this.ppuRegisters.OAMDATA.Write(value); break;
                case 5: this.ppuRegisters.PPUSCROLL.Write(value); break;
                case 6: this.ppuRegisters.PPUADDR.Write(value); break;
                default: this.ppuRegisters.PPUDATA.Write(value); break;
            }
        }

        private void WriteRegister(int index, byte value)
        {
            switch (index)
            {
                case PPURegisterAddresses.OAMDMA:
                    this.ppuRegisters.OAMDMA.Write(value);
                    break;
                case 0x4016:
                    // The strobe line at $4016 goes to both controller ports.
                    this.Controller1?.Write(index, value);
                    this.Controller2?.Write(index, value);
                    break;
                default:
                    // $4000-$4013, $4015 and $4017 (the frame counter, not controller 2) are APU registers.
                    // Nothing else lives here: no supported mapper uses $4020-$5FFF.
                    if (index <= 0x4017)
                    {
                        this.apu.Write(index, value);
                    }

                    break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int GetOffset(Range range, int index)
        {
            if (range.Min == 0)
            {
                return index;
            }

            return index - range.Min;
        }

        public void BulkTransfer(ushort startAddress, Span<byte> destinationArray, int destinationIndex, int size)
        {
        }

        private void OnControllerChanged(object sender, ControllerChangedArgs e)
        {
            var args = e;

            switch (args.ControllerId)
            {
                case ControllerId.Controller1:
                    this.Controller1 = args.Controller;
                    break;
                case ControllerId.Controller2:
                    this.Controller2 = args.Controller;
                    break;
                case ControllerId.Unknown:
                default:
                    throw new InvalidOperationException();
            }
        }

        public void AttachHandler(IExternalHandler handler)
        {
            this.mapper = handler;

            // Tell the mapper which CPU ranges it serves, so it can map its SRAM and PRG-ROM banks.
            // Without this, mappers that set up their banks in AddMemorySegment (NROM, UNROM, CNROM, MMC1) have no PRG-ROM.
            handler.AddMemorySegment(new External(0x6000, 0x7FFF, "SRAM"));
            handler.AddMemorySegment(new External(0x8000, 0xBFFF, "PRG-ROM Lower Bank"));
            handler.AddMemorySegment(new External(0xC000, 0xFFFF, "PRG-ROM Upper Bank"));
        }

        // TODO: How about some base classes Chad?  No need to interface it all to hell.
        public int Count => throw new NotImplementedException();
        public string Name => throw new NotImplementedException();
        public Range Range => throw new NotImplementedException();
        public void Clear() => throw new NotImplementedException();
        public bool IsReadOnly => throw new NotImplementedException();
        public Range GetRange() => throw new NotImplementedException();
        public byte[] GetBytes() => throw new NotImplementedException();
        public void Add(IMemorySegment item) => throw new NotImplementedException();
        public bool ContainsIndex(int index) => throw new NotImplementedException();
        public bool IsIndexInRange(int index) => throw new NotImplementedException();
        IEnumerator IEnumerable.GetEnumerator() => throw new NotImplementedException();
        public bool Remove(IMemorySegment item) => throw new NotImplementedException();
        public int GetOffsetInSegment(int index) => throw new NotImplementedException();
        public Action<int, byte> AfterReadAction => throw new NotImplementedException();
        public Action<int, byte> AfterWriteAction => throw new NotImplementedException();
        public bool Contains(IMemorySegment item) => throw new NotImplementedException();
        public void Write(int index, ushort value) => throw new NotImplementedException();
        public IEnumerator<IMemorySegment> GetEnumerator() => throw new NotImplementedException();
        public IEnumerable<IMemorySegment> GetMemorySegments() => throw new NotImplementedException();
        public void CopyTo(IMemorySegment[] array, int arrayIndex) => throw new NotImplementedException();
        IEnumerable<IMemorySegment> IMemoryMap.GetMemorySegments() => throw new NotImplementedException();
        public IEnumerable<T> GetMemorySegments<T>() where T : IMemorySegment => throw new NotImplementedException();
        public T GetMemorySegment<T>(string segmentName) where T : IMemorySegment => (T)(IMemorySegment)this;
        public void CopyBytes(ushort startAddress, Span<byte> destination, int destinationIndex, int length) => throw new NotImplementedException();
    }
}
