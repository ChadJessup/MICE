using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace MICE.Common.SaveStates
{
    /// <summary>
    /// Reads a save state written by <see cref="StateWriter"/>, in the same order. Reading past the end, a section tag
    /// that doesn't match, or a block of the wrong size throws <see cref="InvalidDataException"/>.
    /// </summary>
    public ref struct StateReader
    {
        private readonly ReadOnlySpan<byte> data;
        private int position;

        public StateReader(ReadOnlySpan<byte> data)
        {
            this.data = data;
            this.position = 0;
        }

        /// <summary>
        /// Gets the number of bytes read so far.
        /// </summary>
        public int Position => this.position;

        /// <summary>
        /// Gets whether everything has been read.
        /// </summary>
        public bool IsAtEnd => this.position == this.data.Length;

        /// <summary>
        /// Reads a component's section tag and checks it is the one expected.
        /// </summary>
        public void BeginSection(string name)
        {
            var start = this.position;
            var tag = this.ReadUInt32();
            if (tag != StateSection.GetTag(name))
            {
                throw new InvalidDataException($"Save state is corrupt or from another version: expected section '{name}' at byte {start}.");
            }
        }

        public bool ReadBool() => this.ReadByte() != 0;

        public byte ReadByte() => this.Take(1)[0];

        public sbyte ReadSByte() => (sbyte)this.ReadByte();

        public short ReadInt16() => BinaryPrimitives.ReadInt16LittleEndian(this.Take(2));

        public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(this.Take(2));

        public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(this.Take(4));

        public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(this.Take(4));

        public long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(this.Take(8));

        public ulong ReadUInt64() => BinaryPrimitives.ReadUInt64LittleEndian(this.Take(8));

        public string ReadString() => System.Text.Encoding.UTF8.GetString(this.ReadBytes());

        public float ReadSingle() => BinaryPrimitives.ReadSingleLittleEndian(this.Take(4));

        public double ReadDouble() => BinaryPrimitives.ReadDoubleLittleEndian(this.Take(8));

        /// <summary>
        /// Reads a block written by <see cref="StateWriter.WriteBytes"/> into <paramref name="destination"/>, which must be
        /// exactly its size.
        /// </summary>
        public void ReadBytes(Span<byte> destination) => this.ReadBlock(destination).CopyTo(destination);

        /// <summary>
        /// Reads a block written by <see cref="StateWriter.WriteBytes"/> and returns it (valid as long as the state's data is).
        /// </summary>
        public ReadOnlySpan<byte> ReadBytes()
        {
            var length = this.ReadInt32();
            if (length < 0)
            {
                throw new InvalidDataException($"Save state is corrupt: negative block length at byte {this.position - 4}.");
            }

            return this.Take(length);
        }

        public void ReadInts(Span<int> destination) => this.ReadBytes(MemoryMarshal.AsBytes(destination));

        public void ReadLongs(Span<long> destination) => this.ReadBytes(MemoryMarshal.AsBytes(destination));

        public void ReadBools(Span<bool> destination)
        {
            var block = this.ReadBlock(MemoryMarshal.AsBytes(destination));
            for (int i = 0; i < destination.Length; i++)
            {
                // Any non-zero byte is true (a bool's storage must only ever hold 0 or 1).
                destination[i] = block[i] != 0;
            }
        }

        private ReadOnlySpan<byte> ReadBlock(Span<byte> destination)
        {
            var start = this.position;
            var block = this.ReadBytes();
            if (block.Length != destination.Length)
            {
                throw new InvalidDataException($"Save state doesn't match this machine: a block at byte {start} is {block.Length} bytes, expected {destination.Length}.");
            }

            return block;
        }

        private ReadOnlySpan<byte> Take(int count)
        {
            if (this.position + count > this.data.Length)
            {
                throw new InvalidDataException("Save state is truncated.");
            }

            var span = this.data.Slice(this.position, count);
            this.position += count;
            return span;
        }
    }
}
