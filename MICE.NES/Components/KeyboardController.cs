using MICE.Common.SaveStates;
using MICE.Components.Memory;
using MICE.Nintendo.Interfaces;
using System;
using Range = MICE.Common.Misc.Range;

namespace MICE.Nintendo.Components
{
    public class KeyboardController2 : MemorySegment, INESInput
    {
        private int readCount = 0;

        public KeyboardController2(Range memoryRange, string name)
            : base(memoryRange, name)
        {
        }

        public NESInputs Inputs { get; private set; }
        public bool IsReadingInputs { get; private set; }
        public bool IsStrobing { get; private set; }

        public override byte ReadByte(int index)
        {
            if (this.IsStrobing)
            {
                return this.BuildReturnValue(this.GetInput(NESInputs.A));
            }

            switch (this.readCount++)
            {
                case 0:
                    return this.BuildReturnValue(this.GetInput(NESInputs.A));
                case 1:
                    return this.BuildReturnValue(this.GetInput(NESInputs.B));
                case 2:
                    return this.BuildReturnValue(this.GetInput(NESInputs.Select));
                case 3:
                    return this.BuildReturnValue(this.GetInput(NESInputs.Start));
                case 4:
                    return this.BuildReturnValue(this.GetInput(NESInputs.Up));
                case 5:
                    return this.BuildReturnValue(this.GetInput(NESInputs.Down));
                case 6:
                    return this.BuildReturnValue(this.GetInput(NESInputs.Left));
                case 7:
                    return this.BuildReturnValue(this.GetInput(NESInputs.Right));
                default:
                    return this.BuildReturnValue(isPressed: true);
            }
        }

        private byte BuildReturnValue(bool isPressed) => (byte)(0b01000000 | (isPressed ? 1 : 0));
        private bool GetInput(NESInputs input) => this.Inputs.HasFlag(input);
        public void InputsChanged(NESInputs inputs) => this.Inputs = inputs;

        public override void Write(int index, byte value)
        {
            // Only bit 0 is the strobe line. While it's high the shift register keeps reloading (reads give A);
            // a write that leaves it low doesn't reload anything.
            this.IsStrobing = (value & 1) == 1;
            this.IsReadingInputs = !this.IsStrobing;

            if (this.IsStrobing)
            {
                this.readCount = 0;
            }
        }

        /// <summary>
        /// Writes the controller's state for a save state: the buttons held and the shift register's position.
        /// </summary>
        public void SaveState(StateWriter writer)
        {
            writer.BeginSection("Controller");
            writer.Write((int)this.Inputs);
            writer.Write(this.readCount);
            writer.Write(this.IsReadingInputs);
            writer.Write(this.IsStrobing);
        }

        public void LoadState(ref StateReader reader)
        {
            reader.BeginSection("Controller");
            this.Inputs = (NESInputs)reader.ReadInt32();
            this.readCount = reader.ReadInt32();
            this.IsReadingInputs = reader.ReadBool();
            this.IsStrobing = reader.ReadBool();
        }

        public override byte[] GetBytes() => throw new NotImplementedException();
        public override ushort ReadShort(int index) => throw new NotImplementedException();
        public override void Write(int index, ushort value) => throw new NotImplementedException();
        public override void CopyBytes(ushort startAddress, Span<byte> destination, int destinationIndex, int length) => throw new NotImplementedException();
    }
}
