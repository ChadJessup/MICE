using MICE.Common.Helpers;
using MICE.Common.Interfaces;
using MICE.PPU.RicohRP2C02.Components;
using MICE.PPU.RicohRP2C02.Handlers;
using System;
using System.Runtime.CompilerServices;

namespace MICE.PPU.RicohRP2C02
{
    // Some notes: http://problemkaputt.de/everynes.htm#pictureprocessingunitppu

    public class RicohRP2C02 : IMicroprocessor
    {
        public static class Constants
        {
            public const int ScanlinesPerFrame = 262;
            public const int CyclesPerScanline = 341;
            public const int NTSCWidth = 256;
            public const int NTSCHeight = 224;
        }

        public RicohRP2C02(
            IPPUMemoryMap memoryMap,
            PPURegisters registers,
            PPUInternalRegisters internalRegisters,
            ScrollHandler scrollHandler,
            PaletteHandler paletteHandler,
            BackgroundHandler backgroundHandler,
            PixelMuxer pixelMuxer,
            SpriteHandler spriteHandler)
        {
            this.InternalRegisters = internalRegisters;

            this.Registers = registers;
            this.MemoryMap = (PPURawMemoryMap)memoryMap;
            this.ScrollHandler = scrollHandler;

            this.PaletteHandler = paletteHandler;
            this.BackgroundHandler = backgroundHandler;
            this.SpriteHandler = spriteHandler;
            this.PixelMuxer = pixelMuxer;
        }

        private static class OpenBus
        {
            // Bits of the PPU's I/O latch decay to 0 if not refreshed for about 600 ms; 30 frames is about 500 ms.
            public const int DecayFrames = 30;
        }

        private byte registerLatch;
        private readonly long[] latchBitRefreshFrame = new long[8];

        /// <summary>
        /// Gets or sets the PPU's I/O latch ("decay register"), which reads of write-only registers and undriven bits return.
        /// Setting it (any register write) refreshes all 8 bits.
        /// </summary>
        public byte RegisterLatch
        {
            get
            {
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((this.registerLatch & (1 << bit)) != 0 && this.FrameNumber - this.latchBitRefreshFrame[bit] > OpenBus.DecayFrames)
                    {
                        this.registerLatch &= (byte)~(1 << bit);
                    }
                }

                return this.registerLatch;
            }

            set => this.RefreshLatch(value, 0xFF);
        }

        /// <summary>
        /// Refreshes the latch bits a register read drives (given by <paramref name="mask"/>).
        /// </summary>
        public void RefreshLatch(byte value, byte mask)
        {
            this.registerLatch = (byte)((this.registerLatch & ~mask) | (value & mask));

            for (int bit = 0; bit < 8; bit++)
            {
                if ((mask & (1 << bit)) != 0)
                {
                    this.latchBitRefreshFrame[bit] = this.FrameNumber;
                }
            }
        }
        public bool IsPowered { get; private set; }
        public byte[] ScreenData { get; private set; } = new byte[256 * 240];

        /// <summary>
        /// Gets the Primary Object Attribute Memory (OAM) memory.
        /// This holds up to 64 sprites for the frame.
        /// </summary>
        public OAM PrimaryOAM { get; } = new OAM(256);

        /// <summary>
        /// Gets the Secondary Object Attribute Memory (OAM) memory.
        /// This holds up to 8 sprites for the current scanline.
        /// </summary>
        public OAM SecondaryOAM { get; } = new OAM(32);

        public BackgroundHandler BackgroundHandler { get; private set; }
        public PaletteHandler PaletteHandler { get; private set; }
        public SpriteHandler SpriteHandler { get; private set; }
        public ScrollHandler ScrollHandler { get; private set; }
        public PixelMuxer PixelMuxer { get; private set; }

        public IPPUMemoryMap MemoryMap { get; private set; }

        /// <summary>
        /// Gets the externally accessible PPU Registers. These are manipulated via the CPU.
        /// </summary>
        public PPURegisters Registers { get; private set; }

        /// <summary>
        /// Gets the internal-only PPU Registers. These are manipulated only via the PPU.
        /// </summary>
        public PPUInternalRegisters InternalRegisters { get; private set; }

        /// <summary>
        /// Gets or sets the VRAM Address Increment.
        /// False = add 1, going across.
        /// True = add 32, going down.
        /// </summary>
        public VRAMAddressIncrements VRAMAddressIncrement
        {
            get => this.Registers.PPUCTRL.GetBit(2) ? VRAMAddressIncrements.Down32 : VRAMAddressIncrements.Across1;
            set => this.Registers.PPUCTRL.SetBit(2, value == VRAMAddressIncrements.Down32 ? true : false);
        }

        /// <summary>
        /// Gets or sets a value when the PPU is set to master/external mode. Not really used.
        /// </summary>
        public bool IsPPUMaster
        {
            get => this.Registers.PPUCTRL.GetBit(6);
            set => this.Registers.PPUCTRL.SetBit(6, value);
        }

        /// <summary>
        /// Gets or sets a value when a Nonmaskable Interrupt was requested by the CPU.
        /// </summary>
        public bool WasNMIRequested
        {
            get => this.Registers.PPUCTRL.GetBit(7);
            set => this.Registers.PPUCTRL.SetBit(7, value);
        }

        /// <summary>
        /// Gets the state of the PPU's NMI output line: high while the VBlank flag is set and NMI is enabled in PPUCTRL.
        /// The CPU triggers an NMI on the line's rising edge.
        /// </summary>
        public bool ShouldNMInterrupt => this.IsVBlank && this.WasNMIRequested;

        /// <summary>
        /// Gets or sets a value when in a VBlank period.
        /// </summary>
        public bool IsVBlank
        {
            get => this.Registers.PPUSTATUS.GetBit(7);
            set => this.Registers.PPUSTATUS.SetBit(7, value);
        }

        /// <summary>
        /// Gets the current scan line that the PPU is working on.
        /// </summary>
        public int ScanLine { get; private set; }

        /// <summary>
        /// Gets the current cycle (or tick) of the PPU on the current scanline.
        /// There should be 3 PPU cycles per CPU cycle.
        /// Each PPU cycle is a single pixel.
        /// The cycle resets to zero after a scanline is complete.
        /// </summary>
        public int Cycle { get; private set; }

        /// <summary>
        /// Number of the current frame being rendered.
        /// </summary>
        public long FrameNumber { get; private set; }

        public void ClearOutput()
        {
            for (int i = 0; i < this.ScreenData.Length; i++)
            {
                this.ScreenData[i] = 0x0F;
            }
        }

        /// <summary>
        /// Gets a value indicating if the Frame is even or odd.
        /// </summary>
        public bool IsFrameEven => this.FrameNumber % 2 == 0;

        // PPUMASK bit 3 (show background) or bit 4 (show sprites).
        public bool IsRenderingEnabled => (this.Registers.PPUMASK.ReadInternal() & 0x18) != 0;

        public bool IsPreRenderLine => this.ScanLine == -1;
        public bool IsVisibleLine => this.ScanLine >= 0 && this.ScanLine <= 239;
        public bool IsVisibleCycle => this.Cycle >= 1 && this.Cycle <= 256;
        public bool IsPostRenderLine => this.ScanLine == 240;
        public bool IsRenderLine => this.IsVisibleLine || this.IsPreRenderLine;

        public bool IsFetchLine => this.IsRenderLine;
        public bool IsFetchCycle => this.IsVisibleCycle || (this.Cycle >= 321 && this.Cycle <= 336);
        public bool ShouldFetch => this.IsRenderingEnabled && this.IsFetchLine && this.IsFetchCycle;

        public bool ShouldIncrementHorizontal => this.IsRenderingEnabled && this.IsRenderLine && this.IsFetchCycle && this.Cycle % 8 == 0;
        public bool ShouldIncrementVertical => this.IsRenderingEnabled && this.IsRenderLine && this.Cycle == 256;

        public bool ShouldCopyVertical => this.IsRenderingEnabled && this.IsPreRenderLine && (this.Cycle >= 280 && this.Cycle <= 304);
        public bool ShouldCopyHorizontalBits => this.IsRenderingEnabled && this.IsRenderLine && this.Cycle == 257;

        public bool ShouldSetVBlank => this.IsPostRenderLine && this.Cycle == 1;

        public int Step()
        {
            this.dotCount++;

            // A scanline is 341 dots (0-340).
            if (++this.Cycle > 340)
            {
                this.ScanLine++;

                this.Cycle = 0;

                if (this.ScanLine == 240)
                {
                    this.FrameNumber++;
                }
                else if (this.ScanLine == 261)
                {
                    this.ScanLine = -1;
                }
                else if (this.ScanLine == 0 && this.FrameNumber % 2 != 0 && this.IsRenderingEnabled)
                {
                    // Odd frames with rendering enabled are one dot shorter.
                    this.Cycle = 1;
                }
            }

            var cycle = this.Cycle;
            var scanLine = this.ScanLine;

            // Post-render line and vertical blank (240-260).
            if (scanLine >= 240)
            {
                if (scanLine == 241 && cycle == 1)
                {
                    this.HandleVerticalBlankLines();
                }

                return 0;
            }

            // Pre-render (-1) and visible (0-239) lines.
            var isRenderingEnabled = this.IsRenderingEnabled;

            if (scanLine >= 0)
            {
                if (cycle >= 1 && cycle <= 256)
                {
                    if (isRenderingEnabled)
                    {
                        this.DrawPixel(cycle - 1, scanLine);
                    }
                    else
                    {
                        this.DrawBackdrop(cycle - 1, scanLine);
                    }

                    if (cycle == 64)
                    {
                        this.SecondaryOAM.Data.Clear(0xFF);
                    }
                    else if (cycle >= 65)
                    {
                        // Sprite evaluation reads OAM on odd dots 65-255; it's what sets the overflow flag.
                        if (cycle == 65)
                        {
                            this.SpriteHandler.StartOverflowEvaluation();
                        }

                        if ((cycle & 1) == 1 && isRenderingEnabled)
                        {
                            this.SpriteHandler.StepOverflowEvaluation(this.PrimaryOAM, scanLine);
                        }
                    }
                }
                else if (cycle == 257)
                {
                    // Sprites are evaluated at the end of a line for the next line,
                    // which is why sprites appear one line below their OAM Y coordinate.
                    if (isRenderingEnabled)
                    {
                        this.SpriteHandler.EvaluateSpritesOnScanline(this.PrimaryOAM, scanLine, cycle);
                    }
                    else
                    {
                        this.SpriteHandler.ClearSprites();
                    }
                }
            }
            else if (cycle == 1)
            {
                this.IsVBlank = false;
                this.SpriteHandler.WasSprite0Hit = false;
                this.SpriteHandler.WasSpriteOverflow = false;
            }

            if (!isRenderingEnabled)
            {
                return 0;
            }

            // OAMADDR is reset during sprite tile loading, but only while rendering.
            if (cycle >= 257 && cycle <= 320)
            {
                this.Registers.OAMADDR.WriteInternal(0);
            }

            if ((cycle >= 1 && cycle <= 256) || (cycle >= 321 && cycle <= 336))
            {
                this.Fetch();

                if ((cycle & 0x07) == 0)
                {
                    this.ScrollHandler.IncrementCoarseX();
                }
            }

            if (cycle == 256)
            {
                this.ScrollHandler.IncrementCoarseY();
            }
            else if (cycle == 257)
            {
                this.ScrollHandler.CopyHorizontalBits();
            }
            else if (scanLine == -1 && cycle >= 280 && cycle <= 304)
            {
                this.ScrollHandler.CopyVerticalBits();
            }

            return 0;
        }

        public void PowerOn(Action cycleComplete)
        {
            this.Registers.PPUADDR.ReadByteInsteadAction = (_, value) => this.RegisterLatch;
            this.Registers.PPUADDR.AfterWriteAction = (_, value) =>
            {
                this.RegisterLatch = value;
                this.UpdatePPUAddress(value);
            };


            this.Registers.PPUMASK.ReadByteInsteadAction = (_, value) => this.RegisterLatch;
            this.Registers.PPUMASK.AfterWriteAction = (address, value) => this.RegisterLatch = value;


            this.Registers.PPUSCROLL.ReadByteInsteadAction = (_, value) => this.RegisterLatch;
            this.Registers.PPUSCROLL.AfterWriteAction = (address, value) =>
            {
                this.RegisterLatch = (byte)value;
                this.ScrollHandler.PPUScrollWrittenTo(address, value);
            };


            this.Registers.PPUCTRL.ReadByteInsteadAction = (_, value) => this.RegisterLatch;
            this.Registers.PPUCTRL.AfterWriteAction = (address, value) =>
            {
                this.RegisterLatch = value;
                this.InternalRegisters.t = (ushort)((this.InternalRegisters.t & 0xF3FF) | ((value & 0x03) << 10));
            };


            this.Registers.PPUDATA.ReadShortInsteadAction = (_, value) => this.InternalRegisters.v;
            this.Registers.PPUDATA.AfterReadAction = (_, value) =>
            {
                if (this.wasPPUDATAReadIgnored)
                {
                    return;
                }

                // Reads refresh the I/O latch too; palette reads only drive the low 6 bits.
                this.RefreshLatch(value, this.lastPPUDATAReadWasPalette ? (byte)0x3F : (byte)0xFF);
                this.InternalRegisters.v += (ushort)this.VRAMAddressIncrement;
            };
            this.Registers.PPUDATA.AfterWriteAction = (_, value) =>
            {
                this.RegisterLatch = value;

                this.MemoryMap.Write(this.InternalRegisters.v, value);
                this.InternalRegisters.v += (ushort)this.VRAMAddressIncrement;
            };

            this.Registers.PPUDATA.ReadByteInsteadAction = (_, value) =>
            {
                // Two $2007 reads on back-to-back CPU cycles: the PPU hasn't finished the first one, so the second
                // returns the I/O latch and doesn't touch the buffer or the address (Mesen: 6 PPU dots).
                this.wasPPUDATAReadIgnored = this.dotCount - this.lastPPUDATAReadDot < 6;
                if (this.wasPPUDATAReadIgnored)
                {
                    return this.RegisterLatch;
                }

                this.lastPPUDATAReadDot = this.dotCount;

                if ((this.InternalRegisters.v & 0x3FFF) >= 0x3F00)
                {
                    this.lastPPUDATAReadWasPalette = true;

                    // Palette entries are 6 bits; the top 2 bits come from the I/O latch.
                    var paletteByte = this.MemoryMap.ReadByte(this.InternalRegisters.v);
                    this.MemoryMap.ReadBuffer = this.MemoryMap.ReadByte((ushort)(this.InternalRegisters.v - 0x1000));

                    // Greyscale (PPUMASK bit 0) applies to palette reads too.
                    return (byte)((this.ApplyGrayScale((byte)(paletteByte & 0x3F))) | (this.RegisterLatch & 0xC0));
                }

                this.lastPPUDATAReadWasPalette = false;
                var temp = this.MemoryMap.ReadBuffer;
                this.MemoryMap.ReadBuffer = this.MemoryMap.ReadByte(this.InternalRegisters.v);

                return temp;
            };


            this.Registers.PPUSTATUS.AfterWriteAction = (_, value) => this.RegisterLatch = value;
            this.Registers.PPUSTATUS.AfterReadAction = (_, value) =>
            {
                this.InternalRegisters.w = true;
                this.IsVBlank = false;

                // The 3 status bits are driven onto the bus, the low 5 bits stay from the latch.
                this.RefreshLatch(value, 0xE0);

                // Clearing VBlank here drops the NMI line. Reading within a clock or two of VBlank being set clears it
                // before the CPU samples the line, which is how the hardware suppresses that NMI.
            };

            this.Registers.PPUSTATUS.ReadByteInsteadAction = (_, value) =>
            {
                // Reading one clock before VBlank is set reads it as clear, and the flag and NMI never happen that frame.
                if (this.ScanLine == 241 && this.Cycle == 0)
                {
                    this.preventVBlank = true;
                }

                byte result = (byte)(this.RegisterLatch & 0b00011111);

                if (this.SpriteHandler.WasSpriteOverflow)
                {
                    result |= 0b00100000;
                }

                if (this.SpriteHandler.WasSprite0Hit)
                {
                    result |= 0b01000000;
                }

                if (this.IsVBlank)
                {
                    result |= 0b10000000;
                }

                return (byte)result;
            };

            this.Registers.OAMADDR.ReadByteInsteadAction = (_, value) => this.RegisterLatch;
            this.Registers.OAMADDR.AfterWriteAction = (_, value) => this.RegisterLatch = value;

            // While rendering, dots 1-64 of a visible line clear secondary OAM, and $2004 reads return $FF.
            this.Registers.OAMDATA.ReadByteInsteadAction = (_, value) =>
                this.IsRenderingEnabled && this.ScanLine >= 0 && this.ScanLine < 240 && this.Cycle >= 1 && this.Cycle <= 64
                    ? (byte)0xFF
                    : this.PrimaryOAM[this.Registers.OAMADDR.ReadInternal()];
            this.Registers.OAMDATA.AfterReadAction = (_, value) => this.RegisterLatch = value;
            this.Registers.OAMDATA.AfterWriteAction = (_, value) =>
            {
                this.RegisterLatch = value;

                byte oamADDR = this.Registers.OAMADDR.ReadInternal();

                // While rendering (pre-render and visible lines) a $2004 write doesn't reach OAM; it only bumps the
                // high 6 bits of OAMADDR.
                if (this.IsRenderingEnabled && this.ScanLine < 240)
                {
                    this.Registers.OAMADDR.WriteInternal((byte)(oamADDR + 4));
                    return;
                }

                this.WriteOAM(oamADDR, value);
                this.Registers.OAMADDR.WriteInternal(++oamADDR);
            };

            this.Registers.OAMDMA.ReadByteInsteadAction = (_, value) => this.RegisterLatch;

            this.IsPowered = true;
            this.Restart();
        }

        /// <summary>
        /// The reset button: PPUCTRL, PPUMASK and the write toggle are cleared; VRAM, OAM and palettes are kept.
        /// </summary>
        public void SoftReset()
        {
            this.Registers.PPUCTRL.Write(0);
            this.Registers.PPUMASK.Write(0);
            this.InternalRegisters.w = true;
            this.InternalRegisters.t = 0;
            this.ScrollHandler.FineXScroll = 0;
            this.MemoryMap.ReadBuffer = 0;
        }

        public void Restart()
        {
            this.Registers.PPUCTRL.Write(0);
            this.Registers.PPUMASK.Write(0);
            this.Registers.PPUSTATUS.Write(0);

            this.Registers.OAMADDR.Write(0);
            this.Registers.PPUSCROLL.WriteInternal(0);

            this.InternalRegisters.w = true;

            this.FrameNumber = 1;
            this.ScanLine = -1;
            this.Cycle = 340;

            // Palette RAM isn't cleared at power-on; these are the values blargg's NES had (power_up_palette test).
            for (int i = 0; i < PowerUpPalette.Length; i++)
            {
                this.MemoryMap.Write(0x3F00 + i, PowerUpPalette[i]);
            }

            this.ClearOutput();
        }

        private static readonly byte[] PowerUpPalette =
        {
            0x09, 0x01, 0x00, 0x01, 0x00, 0x02, 0x02, 0x0D, 0x08, 0x10, 0x08, 0x24, 0x00, 0x00, 0x04, 0x2C,
            0x09, 0x01, 0x34, 0x03, 0x00, 0x04, 0x00, 0x14, 0x08, 0x3A, 0x00, 0x02, 0x00, 0x20, 0x2C, 0x08,
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void DrawPixel(int x, int y)
        {
            var backgroundPixel = BackgroundHandler.GetBackgroundPixel(x, y);
            (byte spritePixel, Sprite sprite) drawnSprite = SpriteHandler.GetSpritePixel(x, y, this.PrimaryOAM);

            byte muxedPixel = PixelMuxer.MuxPixel(drawnSprite, backgroundPixel, BackgroundHandler.CurrentTile);

            this.ScreenData[(y * Constants.NTSCWidth) + x] = this.ApplyGrayScale(muxedPixel);

            this.HandleSprite0Hit(x, y, drawnSprite);
        }

        /// <summary>
        /// With rendering disabled the PPU outputs the backdrop color (palette entry $3F00).
        /// </summary>
        private void DrawBackdrop(int x, int y)
            => this.ScreenData[(y * Constants.NTSCWidth) + x] = this.ApplyGrayScale(this.PaletteHandler.UniversalBackgroundColor);

        // PPUMASK bit 0: grayscale keeps only the brightness column of the palette.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte ApplyGrayScale(byte color)
            => (this.Registers.PPUMASK.ReadInternal() & 0x01) != 0 ? (byte)(color & 0x30) : color;

        private void Fetch()
        {
            this.BackgroundHandler.NextCycle();

            switch (this.Cycle % 8)
            {
                case 1:
                    this.BackgroundHandler.FetchNametableByte();
                    break;
                case 3:
                    this.BackgroundHandler.FetchAttributeByte();
                    break;
                case 5:
                    this.BackgroundHandler.FetchLowBGTile();
                    break;
                case 7:
                    this.BackgroundHandler.FetchHighBGTile();
                    break;
                case 0:
                    this.BackgroundHandler.StoreTileData();
                    break;
            }
        }

        /// <summary>
        /// Writes a byte of OAM. Bits 2-4 of a sprite's attribute byte don't exist in OAM and read back as 0.
        /// </summary>
        public void WriteOAM(byte address, byte value)
            => this.PrimaryOAM[address] = (address & 0x03) == 0x02 ? (byte)(value & 0xE3) : value;

        private bool preventVBlank;
        private long dotCount;
        private long lastPPUDATAReadDot = long.MinValue / 2;
        private bool wasPPUDATAReadIgnored;
        private bool lastPPUDATAReadWasPalette;

        private void HandleVerticalBlankLines()
        {
            this.SpriteHandler.ClearSprites();

            // A $2002 read one clock earlier stops the flag (and NMI) for this frame.
            if (this.preventVBlank)
            {
                this.preventVBlank = false;
                return;
            }

            // Raises the NMI line if NMI is enabled.
            this.IsVBlank = true;
        }

        private void HandleSprite0Hit(int x, int y, (byte spritePixel, Sprite sprite) drawnSprite)
        {
            // Sprite 0 hit: an opaque pixel of sprite 0 over an opaque background pixel, never at x=255,
            // only with both layers shown, and not in the left 8 pixels if either layer is clipped there.
            if (this.SpriteHandler.WasSprite0Hit || x == 255)
            {
                return;
            }

            if (drawnSprite.sprite == null || !drawnSprite.sprite.IsSpriteZero)
            {
                return;
            }

            if (!this.BackgroundHandler.ShowBackground || !this.SpriteHandler.ShowSprites)
            {
                return;
            }

            if (x <= 7 && (!this.BackgroundHandler.DrawLeft8BackgroundPixels || !this.SpriteHandler.DrawLeft8SpritePixels))
            {
                return;
            }

            if (this.BackgroundHandler.CurrentTile.IsTransparentPixel)
            {
                return;
            }

            this.SpriteHandler.WasSprite0Hit = true;
        }

        private void UpdatePPUAddress(byte value)
        {
            if (this.InternalRegisters.w)
            {
                this.InternalRegisters.t = (ushort)((this.InternalRegisters.t & 0x80FF) | ((value & 0x3F) << 8));
                this.InternalRegisters.t.SetBit(14, false);
            }
            else
            {
                this.InternalRegisters.t = (ushort)((this.InternalRegisters.t & 0xFF00) | value);
                this.InternalRegisters.v = this.InternalRegisters.t;
            }

            this.InternalRegisters.w = !this.InternalRegisters.w;
        }

        public void PowerOff()
        {
        }
    }
}
