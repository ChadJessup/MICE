using MICE.Common.Interfaces;
using MICE.Components.Memory;
using MICE.Nintendo.Loaders;
using System;

namespace MICE.Nintendo.Mappers
{
    [Mapper(MemoryMapperIds.GNROM)]
    public class GNROM : NROM
    {
        // private int programBank;
        // private int characterBank;

        // TODO(port): GNROM bank switching isn't implemented; ReadByte returns 0, so GNROM games show a blank screen.
        public GNROM(NESCartridge cartridge, MemoryMapperIds memoryMapperIds = MemoryMapperIds.GNROM)
            : base(cartridge, MemoryMapperIds.GNROM)
        {
        }

        public override void CopyBytes(ushort startAddress, Span<byte> destination, int destinationIndex, int length)
        {
        }

        public override byte ReadByte(int index)
        {
            return 0x0;
        }

        public override void Write(int index, byte value)
        {
        }

        public override void Write(int index, ushort value)
        {
        }
    }
}