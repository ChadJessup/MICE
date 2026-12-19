using System;
using System.Runtime.CompilerServices;

namespace MICE.CPU.MOS6502
{
    public static class AddressingMode
    {
        // Scratch state is per thread, so several emulated CPUs can run side by side on different threads.
        [ThreadStatic]
        private static ushort intermediateAddress;
        [ThreadStatic]
        private static byte operandValue;
        [ThreadStatic]
        private static ushort address;
        [ThreadStatic]
        private static ushort lastBaseAddress;
        [ThreadStatic]
        private static bool lastIndexHadDMA;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetZeroPageX(MOS6502 CPU)
        {
            intermediateAddress = CPU.ReadNextByte();
            var address = (ushort)(intermediateAddress + CPU.Registers.X);
            address &= 0xFF;

            // Dummy read of the un-indexed zero page address while the index is added.
            CPU.DummyReadCycle((ushort)intermediateAddress);
            CPU.IncrementPC();

            return address;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetZeroPageY(MOS6502 CPU)
        {
            intermediateAddress = CPU.ReadNextByte();
            var address = (ushort)(intermediateAddress + CPU.Registers.Y);
            address &= 0xFF;

            // Dummy read of the un-indexed zero page address while the index is added.
            CPU.DummyReadCycle((ushort)intermediateAddress);
            CPU.IncrementPC();

            return address;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetIndirect(MOS6502 CPU)
        {
            intermediateAddress = CPU.ReadNextShort();

            // 6502 bug in indirect JMP...
            if ((intermediateAddress & 0x00FF) == 0xFF)
            {
                byte lowByte = CPU.ReadByteAt(intermediateAddress);
                byte highByte = CPU.ReadByteAt((ushort)(intermediateAddress - 0x00FF));

                return (ushort)(highByte << 8 | lowByte);
            }

            return CPU.ReadShortAt(intermediateAddress);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetZeroPage(MOS6502 CPU)
        {
            var pc = CPU.ReadNextByte();
            CPU.IncrementPC();

            return pc;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetImmediate(MOS6502 CPU)
        {
            var pc = CPU.Registers.PC.Read();

            // The instruction reads its operand itself (on its own cycle); this peek is only for the debug disassembly,
            // and would otherwise be an extra bus access (with side effects when the operand is in I/O space).
            if (MOS6502.IsDebug)
            {
                operandValue = CPU.ReadNextByte(isCycle: false);
            }

            CPU.IncrementPC();

            return pc;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetAbsolute(MOS6502 CPU)
        {
            var nextShort = CPU.ReadNextShort();
            CPU.IncrementPC(2);

            return nextShort;
        }

        /// <summary>
        /// Indexed addressing: writes and read-modify-writes always spend a cycle fixing up the high byte of the address,
        /// reads only spend it when the index crosses a page.
        /// </summary>
        /// <summary>
        /// Gets the address before indexing, for the last indexed instruction (abs,X / abs,Y / (ind),Y).
        /// The unofficial SHA/SHX/SHY/TAS instructions use its high byte.
        /// </summary>
        public static ushort LastBaseAddress { get => lastBaseAddress; private set => lastBaseAddress = value; }

        /// <summary>
        /// Gets whether a DMA halted the CPU during the last indexed instruction's dummy read (just before its write).
        /// </summary>
        public static bool LastIndexHadDMA { get => lastIndexHadDMA; private set => lastIndexHadDMA = value; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ushort Index(MOS6502 CPU, ushort baseAddress, byte index, bool isWrite)
        {
            LastBaseAddress = baseAddress;
            var finalAddress = (ushort)(baseAddress + index);
            var dmaCount = CPU.DMACount;

            if (isWrite || (finalAddress & 0xFF00) != (baseAddress & 0xFF00))
            {
                // The extra cycle is a real (dummy) read from the address before the high byte is fixed,
                // which matters when it hits a register with read side effects like $2002 or $2007.
                CPU.ReadByteAt((ushort)((baseAddress & 0xFF00) | (finalAddress & 0x00FF)));
            }

            LastIndexHadDMA = CPU.DMACount != dmaCount;
            return finalAddress;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetAbsoluteX(MOS6502 CPU, bool isWrite = false)
        {
            intermediateAddress = CPU.ReadNextShort();
            CPU.IncrementPC(2);

            return Index(CPU, intermediateAddress, CPU.Registers.X.ReadInternal(), isWrite);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetAbsoluteXWrite(MOS6502 CPU) => GetAbsoluteX(CPU, isWrite: true);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetAbsoluteY(MOS6502 CPU, bool isWrite = false)
        {
            intermediateAddress = CPU.ReadNextShort();
            CPU.IncrementPC(2);

            return Index(CPU, intermediateAddress, CPU.Registers.Y.ReadInternal(), isWrite);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetIndirectX(MOS6502 CPU)
        {
            var incompleteXAddress = CPU.ReadNextByte();
            CPU.IncrementPC();

            // Dummy read of the zero page address while X is added.
            CPU.DummyReadCycle(incompleteXAddress);

            var intermediateAddress = (byte)(incompleteXAddress + CPU.Registers.X);

            return intermediateAddress == 0xFF
                ? (ushort)(CPU.ReadByteAt(0xFF) | CPU.ReadByteAt(0x00) << 8)
                : CPU.ReadShortAt(intermediateAddress);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetIndirectY(MOS6502 CPU, bool isWrite = false)
        {
            intermediateAddress = CPU.ReadNextByte();
            CPU.IncrementPC();

            var baseAddress = intermediateAddress == 0xFF
                ? (ushort)(CPU.ReadByteAt(0xFF) | CPU.ReadByteAt(0x00) << 8)
                : CPU.ReadShortAt((ushort)intermediateAddress);

            return Index(CPU, baseAddress, CPU.Registers.Y.ReadInternal(), isWrite);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetIndirectYWrite(MOS6502 CPU) => GetIndirectY(CPU, isWrite: true);

        private static ushort GetRelative(MOS6502 CPU) => 0x0000;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort GetAddressedOperand(MOS6502 CPU, OpcodeContainer container)
        {
            operandValue = 0;
            intermediateAddress = 0;
            address = 0;

            switch (container.AddressingMode)
            {
                case AddressingModes.Implied:
                    address = 0x0000;
                    // Dummy read of the next byte in the instruction stream.
                    CPU.DummyReadCycle(CPU.Registers.PC);
                    break;
                case AddressingModes.Accumulator:
                    address = 0x0000;
                    // Dummy read of the next byte in the instruction stream.
                    CPU.DummyReadCycle(CPU.Registers.PC);
                    break;
                case AddressingModes.Immediate:
                    address = AddressingMode.GetImmediate(CPU);
                    break;
                case AddressingModes.Absolute:
                    address = AddressingMode.GetAbsolute(CPU);
                    break;
                case AddressingModes.AbsoluteX:
                    address = AddressingMode.GetAbsoluteX(CPU, container.IsWrite);
                    break;
                case AddressingModes.AbsoluteXWrite:
                    address = AddressingMode.GetAbsoluteXWrite(CPU);
                    break;
                case AddressingModes.AbsoluteY:
                    address = AddressingMode.GetAbsoluteY(CPU, container.IsWrite);
                    break;
                case AddressingModes.Indirect:
                    address = AddressingMode.GetIndirect(CPU);
                    break;
                case AddressingModes.IndirectX:
                    address = AddressingMode.GetIndirectX(CPU);
                    break;
                case AddressingModes.IndirectY:
                    address = AddressingMode.GetIndirectY(CPU, container.IsWrite);
                    break;
                case AddressingModes.IndirectYWrite:
                    address = AddressingMode.GetIndirectYWrite(CPU);
                    break;
                case AddressingModes.ZeroPage:
                    address = AddressingMode.GetZeroPage(CPU);
                    break;
                case AddressingModes.ZeroPageX:
                    address = AddressingMode.GetZeroPageX(CPU);
                    break;
                case AddressingModes.ZeroPageY:
                    address = AddressingMode.GetZeroPageY(CPU);
                    break;
                case AddressingModes.Relative:
                    address = AddressingMode.GetRelative(CPU);
                    break;
                default:
                    throw new InvalidOperationException();
            }

            if (MOS6502.IsDebug)
            {
                CPU.LastAccessedAddress = AddressingMode.GetAddressAsString(CPU, container);
            }

            return address;
        }

        public static string GetAddressAsString(MOS6502 CPU, OpcodeContainer container)
        {
            if (container.Name == "RTS")
            {
                return "";
            }

            switch (container.AddressingMode)
            {
                case AddressingModes.Implied:
                    return "";
                case AddressingModes.Accumulator:
                    return "A";
                case AddressingModes.Indirect:
                    return $"(${intermediateAddress:X4}) @ ${address:X4}";
                case AddressingModes.IndirectYWrite:
                case AddressingModes.IndirectY:
                    return $"(${intermediateAddress:X2}),Y @ ${address:X4}";
                case AddressingModes.IndirectX:
                    return $"(${intermediateAddress:X2},X) @ ${address:X4}";
                case AddressingModes.ZeroPage:
                    return $"${address:X2}";
                case AddressingModes.ZeroPageX:
                    return $"${intermediateAddress:X2},X @ ${address:X2}";
                case AddressingModes.ZeroPageY:
                    return $"${intermediateAddress:X2},Y @ ${address:X2}";
                case AddressingModes.AbsoluteY:
                    return $"${intermediateAddress:X4},Y @ ${address:X4}";
                case AddressingModes.AbsoluteX:
                case AddressingModes.AbsoluteXWrite:
                    return $"${intermediateAddress:X4},X @ ${address:X4}";
                case AddressingModes.Absolute:
                    return $"${address:X4}";
                case AddressingModes.Immediate:
                    return $"#${operandValue:X2}";
                default:
                    return $"0x{address:X4}";
            }
        }

        public static bool NotSamePage(ushort a1, byte a2) => ((a1 + a2) & 0xFF00) != (a1 & 0xFF00);
        public static bool WasSamePage(ushort a1, ushort a2) => AddressingMode.WasSamePage(a1, (byte)a2);
        public static bool WasSamePage(ushort a1, byte a2) => AddressingMode.WasSamePage(a1, (sbyte)a2);
        public static bool WasSamePage(ushort a1, sbyte a2) => ((a1 + a2) & 0xFF00) == (a1 & 0xFF00);
    }
}
