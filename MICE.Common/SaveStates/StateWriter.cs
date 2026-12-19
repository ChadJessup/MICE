using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace MICE.Common.SaveStates
{
    /// <summary>
    /// Writes a save state: a flat, little-endian binary record of every component's state, in the order the components
    /// write it. Each component starts with a section tag (see <see cref="BeginSection"/>), so a reader that gets out of
    /// step with the writer fails at the first component that differs instead of loading garbage.
    /// </summary>
    /// <remarks>
    /// A writer can be reused (<see cref="Reset"/>) so saving many states doesn't allocate a new buffer each time.
    /// </remarks>
    public sealed class StateWriter
    {
        private byte[] buffer;
        private int position;

        public StateWriter(int initialCapacity = 256 * 1024) => this.buffer = new byte[initialCapacity];

        /// <summary>
        /// Gets the number of bytes written so far.
        /// </summary>
        public int Length => this.position;

        /// <summary>
        /// Gets the bytes written so far (valid until the next write).
        /// </summary>
        public ReadOnlySpan<byte> WrittenSpan => this.buffer.AsSpan(0, this.position);

        /// <summary>
        /// Starts writing again from the beginning, keeping the buffer.
        /// </summary>
        public void Reset() => this.position = 0;

        /// <summary>
        /// Copies what was written into a new array.
        /// </summary>
        public byte[] ToArray() => this.WrittenSpan.ToArray();

        /// <summary>
        /// Writes the tag that starts a component's state; <see cref="StateReader.BeginSection"/> checks it.
        /// </summary>
        public void BeginSection(string name) => this.Write(StateSection.GetTag(name));

        public void Write(bool value) => this.Write(value ? (byte)1 : (byte)0);

        public void Write(byte value)
        {
            this.Ensure(1);
            this.buffer[this.position++] = value;
        }

        public void Write(sbyte value) => this.Write((byte)value);

        public void Write(short value)
        {
            this.Ensure(2);
            BinaryPrimitives.WriteInt16LittleEndian(this.buffer.AsSpan(this.position), value);
            this.position += 2;
        }

        public void Write(ushort value)
        {
            this.Ensure(2);
            BinaryPrimitives.WriteUInt16LittleEndian(this.buffer.AsSpan(this.position), value);
            this.position += 2;
        }

        public void Write(int value)
        {
            this.Ensure(4);
            BinaryPrimitives.WriteInt32LittleEndian(this.buffer.AsSpan(this.position), value);
            this.position += 4;
        }

        public void Write(uint value)
        {
            this.Ensure(4);
            BinaryPrimitives.WriteUInt32LittleEndian(this.buffer.AsSpan(this.position), value);
            this.position += 4;
        }

        public void Write(long value)
        {
            this.Ensure(8);
            BinaryPrimitives.WriteInt64LittleEndian(this.buffer.AsSpan(this.position), value);
            this.position += 8;
        }

        public void Write(ulong value)
        {
            this.Ensure(8);
            BinaryPrimitives.WriteUInt64LittleEndian(this.buffer.AsSpan(this.position), value);
            this.position += 8;
        }

        /// <summary>
        /// Writes a string as UTF-8 with its length.
        /// </summary>
        public void Write(string value) => this.WriteBytes(System.Text.Encoding.UTF8.GetBytes(value));

        public void Write(float value)
        {
            this.Ensure(4);
            BinaryPrimitives.WriteSingleLittleEndian(this.buffer.AsSpan(this.position), value);
            this.position += 4;
        }

        public void Write(double value)
        {
            this.Ensure(8);
            BinaryPrimitives.WriteDoubleLittleEndian(this.buffer.AsSpan(this.position), value);
            this.position += 8;
        }

        /// <summary>
        /// Writes a block of bytes with its length, so <see cref="StateReader.ReadBytes"/> can check it fits.
        /// </summary>
        public void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            this.Write(bytes.Length);
            this.Ensure(bytes.Length);
            bytes.CopyTo(this.buffer.AsSpan(this.position));
            this.position += bytes.Length;
        }

        public void WriteInts(ReadOnlySpan<int> values) => this.WriteBlock(values);

        public void WriteLongs(ReadOnlySpan<long> values) => this.WriteBlock(values);

        public void WriteBools(ReadOnlySpan<bool> values) => this.WriteBlock(values);

        // Blocks of numbers are stored in the machine's byte order, as one copy: save states are for this machine (and
        // every platform .NET runs MICE on is little-endian).
        private void WriteBlock<T>(ReadOnlySpan<T> values)
            where T : unmanaged
            => this.WriteBytes(MemoryMarshal.AsBytes(values));

        private void Ensure(int count)
        {
            if (this.position + count <= this.buffer.Length)
            {
                return;
            }

            var newSize = Math.Max(this.buffer.Length * 2, this.position + count);
            Array.Resize(ref this.buffer, newSize);
        }
    }
}
