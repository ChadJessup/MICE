using MICE.Common;
using MICE.Common.Interfaces;
using Serilog;
using System;
using System.Collections.Generic;

namespace MICE.CPU.MOS6502
{
    public class MOS6502 : ICPU
    {
        private static class Constants
        {
            public const int ExtraNMIHandledCycles = 7;
        }

        public Opcodes Opcodes { get; private set; }
        private ushort address;

        public MOS6502(IMemoryMap memoryMap)
            => this.MemoryMap = memoryMap;

        public static long FrequencyHz = 1789773;
        public static bool IsDebug { get; set; }

        public long CurrentOpcodeCycle => (this.CurrentCycle + 1) - this.StartCycle;

        public IReadOnlyDictionary<InterruptType, ushort> InterruptOffsets = new Dictionary<InterruptType, ushort>()
        {
            { InterruptType.BRK, 0xFFFE },
            { InterruptType.IRQ, 0XFFFE },
            { InterruptType.NMI, 0xFFFA },
            { InterruptType.Reset, 0xFFFC},
        };

        public Endianness Endianness { get; } = Endianness.LittleEndian;
        public string LastAccessedAddress { get; set; }
        public byte NextOpcode { get; private set; }
        public IMemoryMap MemoryMap { get; }
        public ushort LastPC { get; set; }

        /// <summary>
        /// Gets or sets a value requesting a non-maskable interrrupt.
        /// </summary>
        public bool PreviousRunIrq { get; set; }

        public bool CurrentRunIrq { get; set; }

        /// <summary>
        /// Gets or sets the current cycle (or tick) or the CPU.  This increments a specific amount for each instruction that occurs.
        /// </summary>
        public long CurrentCycle { get; set; }

        /// <summary>
        /// Gets or sets the cycle at the beginning of the processing of an Opcode.
        /// </summary>
        public long StartCycle { get; set; }

        /// <summary>
        /// Gets or sets the cycle at the end of the processing of an Opcode.
        /// </summary>
        public long EndCycle { get; set; }

        /// <summary>
        /// Gets the Stack for the MOS6502.
        /// This is actually a memory segment that is wrapped in stack-like helpers.
        /// </summary>
        private Stack stack;

        /// <summary>
        /// Gets the MOS6502 Registers.
        /// </summary>
        public Registers Registers { get; private set; }

        /// <summary>
        /// Gets a value indicating if the result of the last calculation needs to be carried over to allow for larger calculations.
        /// </summary>
        public bool IsCarry
        {
            get => this.Registers.P.GetBit(0);
            set => this.Registers.P.SetBit(0, value);
        }

        /// <summary>
        /// Gets or sets a value indicating if the last instruction resulted in 0.
        /// </summary>
        public bool IsZero
        {
            get => this.Registers.P.GetBit(1);
            set => this.Registers.P.SetBit(1, value);
        }

        /// <summary>
        /// Interrupt disable - Set to disable maskable interrupts
        /// </summary>
        public bool AreInterruptsDisabled
        {
            get => this.Registers.P.GetBit(2);
            set => this.Registers.P.SetBit(2, value);
        }

        /// <summary>
        /// Gets or sets a value indicating whether the CPU is in Decimal mode (BCD).
        /// Note: Sometimes marked as 'Unused'.
        /// </summary>
        public bool IsDecimalMode
        {
            get => this.Registers.P.GetBit(3);
            set => this.Registers.P.SetBit(3, value);
        }

        /// <summary>
        /// Gets or sets a value that will cause the CPU to Break.
        /// </summary>
        public bool WillBreak
        {
            get => this.Registers.P.GetBit(4);
            set => this.Registers.P.SetBit(4, value);
        }

        /// <summary>
        /// Reserved bit.
        /// Note: Almost always true?
        /// </summary>
        public bool Reserved
        {
            get => this.Registers.P.GetBit(5);
            set => this.Registers.P.SetBit(5, value);
        }

        /// <summary>
        /// Overflow flag - Set if arithmetic overflow has occurred
        /// </summary>
        public bool IsOverflowed
        {
            get => this.Registers.P.GetBit(6);
            set => this.Registers.P.SetBit(6, value);
        }

        /// <summary>
        /// Negative flag - set if number is negative
        /// </summary>
        public bool IsNegative
        {
            get => this.Registers.P.GetBit(7);
            set => this.Registers.P.SetBit(7, value);
        }

        public bool IsPowered { get; private set; }

        public EventHandler CycleComplete { get; set; }

        public OpcodeContainer CurrentOpcode { get; private set; }

        private static readonly Action NoAction = () => { };

        private Action cycleStart;
        private Action cycleEnd;

        public void PowerOn(Action cycleComplete) => this.PowerOn(cycleComplete, NoAction);

        /// <summary>
        /// Powers on the CPU.
        /// </summary>
        /// <param name="cycleStart">Runs at the start of every CPU cycle, before that cycle's memory access.</param>
        /// <param name="cycleEnd">Runs at the end of every CPU cycle, after that cycle's memory access.</param>
        public void PowerOn(Action cycleStart, Action cycleEnd)
        {
            this.IsPowered = true;
            this.cycleStart = cycleStart;
            this.cycleEnd = cycleEnd;
            this.Reset();
        }

        public void PowerOff() => this.IsPowered = false;
        public int Step() => throw new NotImplementedException();

        public void Reset()
        {
            this.CurrentCycle = -1;
            this.Opcodes = new Opcodes(this);
            this.Registers = new Registers();

            var resetVector = this.InterruptOffsets[InterruptType.Reset];
            var startMemoryLocation = this.MemoryMap.ReadShort(resetVector);
            this.Registers.PC.Write(startMemoryLocation);

            this.stack = new Stack(Stack.Constants.MemoryRange.SliceRange(this.MemoryMap.Data), "Stack");

            this.stack.SetInitialStackPointer(this.Registers.SP);
            this.stack.Push(0x00);
            this.stack.Push(0x00);

            this.Reserved = true;
            this.AreInterruptsDisabled = true;

            this.IsCarry = false;
            this.IsDecimalMode = false;
            this.IsNegative = false;
            this.IsOverflowed = false;
            this.IsZero = false;
            this.WillBreak = false;

            this.Registers.P.Write(0x24);

            // TODO: Move the below to NES specific reset logic...APU specifically...
            // Frame IRQ Enabled - APU
            // this.memoryMap.Write(0x4017, 0x00);

            // All channels disabled.
            this.MemoryMap.Write(0x4015, 0x00);
        }

        public bool HandleIfIRQ()
        {
            if (this.PreviousRunIrq)
            {
                this.HandleInterruptRequest(InterruptType.NMI, this.Registers.PC);

                if (MOS6502.IsDebug)
                {
                    Log.Verbose(" - [NMI - Cycle: {currentCycle}]", this.CurrentCycle);
                }

                return true;
            }

            return false;
        }

        public int FetchInstruction()
        {
            if (MOS6502.IsDebug)
            {
                this.LastAccessedAddress = "";
            }

            this.StartCycle = this.CurrentCycle + 1;

            this.LastPC = this.Registers.PC.Read();

            this.CurrentOpcode = this.Opcodes[this.ReadNextByte()];

            this.IncrementPC();

            return 1;
        }

        /// <summary>
        /// Spends a CPU cycle that doesn't access memory (or whose access has no side effects).
        /// </summary>
        public void CycleFinished()
        {
            ++this.CurrentCycle;

            this.cycleStart();
            this.cycleEnd();
        }

        public int DecodeInstruction()
        {
            this.address = AddressingMode.GetAddressedOperand(this, this.CurrentOpcode);

            return 1;
        }

        public int ExecuteInstruction()
        {
            this.CurrentOpcode.Instruction(this.CurrentOpcode, address);

            this.EndCycle = this.CurrentCycle;

            return (int)(this.EndCycle - this.StartCycle);
        }

        public void SetPCTo(ushort address) => this.Registers.PC.Write(address);
        public void WriteByteAt(ushort address, byte value)
        {
            ++this.CurrentCycle;

            this.cycleStart();
            this.MemoryMap.Write(address, value);
            this.cycleEnd();
        }

        public void IncrementPC(int count = 1) => this.Registers.PC.Write((ushort)(this.Registers.PC + count));

        public ushort ReadShortAt(ushort address) => (ushort)(this.ReadByteAt((ushort)(address + 1)) << 8 | this.ReadByteAt(address));
        public ushort ReadNextShort() => this.ReadShortAt(this.Registers.PC);

        public byte ReadNextByte(bool isCycle = true) => this.ReadByteAt(this.Registers.PC, isCycle);
        public byte ReadByteAt(ushort address, bool isCycle = true)
        {
            if (!isCycle)
            {
                return this.MemoryMap.ReadByte(address);
            }

            ++this.CurrentCycle;

            this.cycleStart();
            var value = this.MemoryMap.ReadByte(address);
            this.cycleEnd();

            return value;
        }

        public void HandleInterruptRequest(InterruptType interruptType, ushort returnAddress, bool isBreak = false)
        {
            // Interrupts take up 7 cycles...
            if (isBreak)
            {
                // BRK already spent 2 cycles on its opcode fetch and padding byte read.
                this.StackPushByte((byte)(returnAddress >> 8));
                this.StackPushByte((byte)(returnAddress & 0xFF));
            }
            else
            {
                // Initial fetch of vector...
                this.CycleFinished();

                // Push return address to stack...usually PC.
                this.StackPushShort(returnAddress);
            }

            // Push P to stack. The B flag only exists in this pushed copy (set for BRK/PHP, clear for NMI/IRQ),
            // and bit 5 always reads as set.
            var status = (byte)(((this.Registers.P.ReadInternal() | 0x20) & ~0x10) | (isBreak ? 0x10 : 0x00));
            this.StackPushByte(status);

            this.AreInterruptsDisabled = true;

            // Set PC to Interrupt vector.
            this.Registers.PC.Write(this.ReadShortAt(this.InterruptOffsets[interruptType]));
        }

        public void StackPushShort(ushort value)
        {
            this.CycleFinished();
            this.StackPushByte((byte)(value >> 8));
            this.StackPushByte((byte)(value & 0b11111111));
        }

        public void StackPushByte(byte value)
        {
            this.CycleFinished();
            this.stack.Push(value);
        }

        public byte StackPopByte()
        {
            this.CycleFinished();
            return this.stack.PopByte();
        }

        public ushort StackPopShort()
        {
            this.CycleFinished();
            var low = this.StackPopByte();
            var high = this.StackPopByte();

            return (ushort)(high << 8 | low);
        }
    }
}
