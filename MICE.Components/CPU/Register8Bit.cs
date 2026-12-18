using System;
using System.Runtime.CompilerServices;

namespace MICE.Components.CPU
{
    public class Register8Bit : Register<byte>
    {
        public Register8Bit(string name, Action<int?, byte>? afterRead = null, Action<int?, byte>? afterWrite = null)
            : base(name, afterRead, afterWrite)
        {
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetBit(int index, bool bit)
            => this.Value = bit
                ? (byte)(this.Value | (1 << index))
                : (byte)(this.Value & ~(1 << index));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool GetBit(int index)
            => (this.Value & (1 << index)) != 0;

        public override void Write(byte value)
        {
            this.Value = value;

            this.AfterWriteAction?.Invoke(null, value);
        }

        public override byte Read()
        {
            var value = this.Value;

            var readInstead = this.ReadByteInsteadAction;
            if (readInstead != null)
            {
                value = readInstead(null, value);
            }

            this.AfterReadAction?.Invoke(null, value);

            return value;
        }

        public override string ToString()
            => $"0x{this.Value:X4} - 0b{Convert.ToString(this.Value, 2).PadLeft(8, '0')} - {this.Name}";

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte ReadInternal() => this.Value;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteInternal(byte value) => this.Value = value;
    }
}
