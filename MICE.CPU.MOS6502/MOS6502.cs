using MICE.Common;
using MICE.Common.Interfaces;
using MICE.Common.SaveStates;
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
        /// Gets or sets whether a (maskable) IRQ was being requested, and not masked by the I flag,
        /// at the end of the previous cycle. Like NMI, IRQs are polled before an instruction's last cycle.
        /// </summary>
        public bool PreviousIRQ { get; set; }

        /// <summary>
        /// Gets or sets whether a (maskable) IRQ is being requested, and not masked by the I flag, at the end of this cycle.
        /// </summary>
        public bool CurrentIRQ { get; set; }

        /// <summary>
        /// Gets or sets a check made just before an IRQ or BRK reads its vector: if it returns true, an NMI arrived
        /// during the sequence and takes it over (the NMI vector is used instead).
        /// </summary>
        public Func<bool>? NMIHijack { get; set; }

        /// <summary>
        /// Gets or sets whether a DMA wants to halt the CPU; it can only do so on a read cycle.
        /// </summary>
        public bool IsDMARequested { get; set; }

        /// <summary>
        /// Gets or sets what runs a requested DMA, given the address the CPU was about to read.
        /// </summary>
        public Action<ushort>? RunDMA { get; set; }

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

        /// <summary>
        /// Gets whether a JAM (KIL) opcode locked the CPU up. It then only reads $FFFF, one cycle at a time, ignoring
        /// interrupts, until a reset.
        /// </summary>
        public bool IsJammed { get; private set; }

        /// <summary>
        /// Locks the CPU up (see <see cref="IsJammed"/>).
        /// </summary>
        public void Jam() => this.IsJammed = true;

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
            this.IsJammed = false;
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

        /// <summary>
        /// Takes a pending NMI, or an unmasked IRQ, at the end of an instruction.
        /// </summary>
        /// <returns>True if an NMI was taken (directly, or by hijacking an IRQ).</returns>
        public bool HandleIfIRQ()
        {
            // A jammed CPU never gets to the end of an instruction, so it never takes an interrupt.
            if (this.IsJammed)
            {
                return false;
            }

            if (this.PreviousRunIrq)
            {
                this.HandleInterruptRequest(InterruptType.NMI, this.Registers.PC);

                if (MOS6502.IsDebug)
                {
                    Log.Verbose(" - [NMI - Cycle: {currentCycle}]", this.CurrentCycle);
                }

                return true;
            }

            if (this.PreviousIRQ)
            {
                return this.HandleInterruptRequest(InterruptType.IRQ, this.Registers.PC);
            }

            return false;
        }

        /// <summary>
        /// Resets the CPU like the reset button: registers keep their values except SP (decremented by 3, as the
        /// interrupt sequence runs with its writes suppressed), the I flag is set and PC comes from the reset vector.
        /// </summary>
        public void SoftReset()
        {
            this.IsJammed = false;
            this.CycleFinished();
            this.CycleFinished();

            for (int i = 0; i < 3; i++)
            {
                this.CycleFinished();
                this.Registers.SP.Write((byte)(this.Registers.SP.ReadInternal() - 1));
            }

            this.AreInterruptsDisabled = true;
            this.PreviousRunIrq = this.CurrentRunIrq = false;
            this.PreviousIRQ = this.CurrentIRQ = false;

            this.Registers.PC.Write(this.ReadShortAt(this.InterruptOffsets[InterruptType.Reset]));
        }

        public int FetchInstruction()
        {
            if (MOS6502.IsDebug)
            {
                this.LastAccessedAddress = "";
            }

            this.StartCycle = this.CurrentCycle + 1;

            // A jammed CPU spends each step on one more read of $FFFF (decode and execute then do nothing).
            if (this.IsJammed)
            {
                this.ReadByteAt(0xFFFF);
                return 1;
            }

            this.LastPC = this.Registers.PC.Read();

            this.CurrentOpcode = this.Opcodes[this.ReadNextByte()];

            this.IncrementPC();

            return 1;
        }

        /// <summary>
        /// Spends a cycle on one of the 6502's dummy reads (implied operands, index fix-ups, stack pre-reads, taken
        /// branches...). The read itself has no effect worth emulating, but like any read cycle a DMA can halt the CPU here.
        /// </summary>
        public void DummyReadCycle()
        {
            if (this.IsDMARequested)
            {
                this.RunDMAAt(this.Registers.PC);
            }

            this.CycleFinished();
        }

        /// <summary>
        /// A dummy read that really reads <paramref name="address"/>, for dummy reads that can hit registers with side
        /// effects (such as the opcode-stream reads of implied instructions and branches, when executing from I/O space).
        /// </summary>
        public void DummyReadCycle(ushort address)
        {
            if (this.IsDMARequested)
            {
                this.RunDMAAt(address);
            }

            this.ReadCycle(address);
        }

        /// <summary>
        /// Gets the number of DMAs that have halted the CPU (a few unofficial opcodes behave differently right after one).
        /// </summary>
        public long DMACount { get; private set; }

        private void RunDMAAt(ushort address)
        {
            var cycle = this.CurrentCycle;
            this.RunDMA?.Invoke(address);

            if (this.CurrentCycle != cycle)
            {
                this.DMACount++;
            }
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
            if (this.IsJammed)
            {
                return 1;
            }

            this.address = AddressingMode.GetAddressedOperand(this, this.CurrentOpcode);

            return 1;
        }

        public int ExecuteInstruction()
        {
            // (JAM itself sets IsJammed during its execution, so this only skips the steps after it.)
            if (!this.IsJammed)
            {
                this.CurrentOpcode.Instruction(this.CurrentOpcode, address);
            }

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

        public ushort ReadShortAt(ushort address)
        {
            // Low byte first, as the 6502 does (the order matters for open bus and register side effects).
            var low = this.ReadByteAt(address);
            var high = this.ReadByteAt((ushort)(address + 1));

            return (ushort)(high << 8 | low);
        }
        public ushort ReadNextShort() => this.ReadShortAt(this.Registers.PC);

        public byte ReadNextByte(bool isCycle = true) => this.ReadByteAt(this.Registers.PC, isCycle);
        public byte ReadByteAt(ushort address, bool isCycle = true)
        {
            if (!isCycle)
            {
                return this.MemoryMap.ReadByte(address);
            }

            // A DMA can only halt the CPU on a read cycle; it runs first, then the CPU's read happens.
            if (this.IsDMARequested)
            {
                this.RunDMAAt(address);
            }

            return this.ReadCycle(address);
        }

        /// <summary>
        /// Spends a cycle reading memory, without letting a DMA halt the CPU first (used by DMA itself).
        /// </summary>
        /// <summary>
        /// Starts a cycle whose memory access someone else does (a DMA unit reading through the CPU's bus); finish it
        /// with <see cref="EndExternalCycle"/>.
        /// </summary>
        public void StartExternalCycle()
        {
            ++this.CurrentCycle;
            this.cycleStart();
        }

        /// <summary>
        /// Ends a cycle started with <see cref="StartExternalCycle"/>.
        /// </summary>
        public void EndExternalCycle() => this.cycleEnd();

        public byte ReadCycle(ushort address)
        {
            ++this.CurrentCycle;

            this.cycleStart();
            var value = this.MemoryMap.ReadByte(address);
            this.cycleEnd();

            return value;
        }

        /// <returns>True if the NMI vector was used (an NMI, or an IRQ/BRK hijacked by an NMI).</returns>
        public bool HandleInterruptRequest(InterruptType interruptType, ushort returnAddress, bool isBreak = false)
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
                this.DummyReadCycle();

                // Push return address to stack...usually PC.
                this.StackPushShort(returnAddress);
            }

            // An NMI detected by the poll before the status push takes over an IRQ or BRK sequence (it uses the NMI vector).
            var isHijackedByNMI = interruptType != InterruptType.NMI && this.NMIHijack?.Invoke() == true;

            // Push P to stack. The B flag only exists in this pushed copy (set for BRK/PHP, clear for NMI/IRQ),
            // and bit 5 always reads as set.
            var status = (byte)(((this.Registers.P.ReadInternal() | 0x20) & ~0x10) | (isBreak ? 0x10 : 0x00));
            this.StackPushByte(status);

            this.AreInterruptsDisabled = true;

            if (isHijackedByNMI)
            {
                interruptType = InterruptType.NMI;
            }

            // Set PC to Interrupt vector.
            this.Registers.PC.Write(this.ReadShortAt(this.InterruptOffsets[interruptType]));

            // The interrupt sequence doesn't poll for interrupts at its end: the handler's first instruction always runs
            // first. (A pending NMI is polled again during that instruction; the I flag is set, so IRQs wait.)
            this.PreviousIRQ = this.CurrentIRQ = false;
            this.PreviousRunIrq = false;

            return interruptType == InterruptType.NMI;
        }

        public void StackPushShort(ushort value)
        {
            // JSR's internal cycle reads the stack (no effect except on the data bus).
            this.DummyReadCycle(this.StackAddress);
            this.StackPushByte((byte)(value >> 8));
            this.StackPushByte((byte)(value & 0b11111111));
        }

        /// <summary>
        /// Pushes a byte: a real write cycle to $0100 + SP (so it drives the data bus), then SP moves down.
        /// </summary>
        public void StackPushByte(byte value)
        {
            this.WriteByteAt(this.StackAddress, value);
            this.Registers.SP.Write((byte)(this.Registers.SP.Read() - 1));
        }

        /// <summary>
        /// Pulls a byte: SP moves up, then a real read cycle from $0100 + SP.
        /// </summary>
        public byte StackPopByte()
        {
            this.Registers.SP.Write((byte)(this.Registers.SP.Read() + 1));
            return this.ReadByteAt(this.StackAddress);
        }

        /// <summary>
        /// Gets the address the stack pointer points at ($0100 + SP).
        /// </summary>
        public ushort StackAddress => (ushort)(0x0100 | this.Registers.SP.Read());

        public ushort StackPopShort()
        {
            this.DummyReadCycle(this.StackAddress);
            var low = this.StackPopByte();
            var high = this.StackPopByte();

            return (ushort)(high << 8 | low);
        }

        /// <summary>
        /// Writes the CPU's state for a save state. States are taken between instructions, so nothing of an instruction
        /// in flight is kept: the decoded operand address and <see cref="AddressingMode"/>'s scratch values are always
        /// set by the next instruction's decode before anything reads them.
        /// </summary>
        public void SaveState(StateWriter writer)
        {
            writer.BeginSection("MOS6502");

            writer.Write(this.Registers.A.ReadInternal());
            writer.Write(this.Registers.X.ReadInternal());
            writer.Write(this.Registers.Y.ReadInternal());
            writer.Write(this.Registers.SP.ReadInternal());
            writer.Write(this.Registers.PC.ReadInternal());
            writer.Write(this.Registers.P.ReadInternal());

            writer.Write(this.CurrentCycle);
            writer.Write(this.StartCycle);
            writer.Write(this.EndCycle);
            writer.Write(this.LastPC);
            writer.Write(this.IsJammed);
            writer.Write(this.PreviousRunIrq);
            writer.Write(this.CurrentRunIrq);
            writer.Write(this.PreviousIRQ);
            writer.Write(this.CurrentIRQ);
            writer.Write(this.IsDMARequested);
            writer.Write(this.DMACount);
        }

        /// <summary>
        /// Restores the state written by <see cref="SaveState"/>. The CPU must be powered on (its cycle callbacks set).
        /// </summary>
        public void LoadState(ref StateReader reader)
        {
            reader.BeginSection("MOS6502");

            this.Registers.A.WriteInternal(reader.ReadByte());
            this.Registers.X.WriteInternal(reader.ReadByte());
            this.Registers.Y.WriteInternal(reader.ReadByte());
            this.Registers.SP.WriteInternal(reader.ReadByte());
            this.Registers.PC.Write(reader.ReadUInt16());
            this.Registers.P.WriteInternal(reader.ReadByte());

            this.CurrentCycle = reader.ReadInt64();
            this.StartCycle = reader.ReadInt64();
            this.EndCycle = reader.ReadInt64();
            this.LastPC = reader.ReadUInt16();
            this.IsJammed = reader.ReadBool();
            this.PreviousRunIrq = reader.ReadBool();
            this.CurrentRunIrq = reader.ReadBool();
            this.PreviousIRQ = reader.ReadBool();
            this.CurrentIRQ = reader.ReadBool();
            this.IsDMARequested = reader.ReadBool();
            this.DMACount = reader.ReadInt64();

            // CurrentOpcode is left as it is: only the debug trace reads it between instructions, and the next fetch sets it.
        }
    }
}
