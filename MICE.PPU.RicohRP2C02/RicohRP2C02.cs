using MICE.Common.Helpers;
using MICE.Common.Interfaces;
using MICE.Common.SaveStates;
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
            this.rawMemoryMap = (PPURawMemoryMap)memoryMap;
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
        /// The background tile number shown in each 8x8 square of the screen (32 x 30, row by row), sampled at each
        /// square's centre as the frame is drawn; 0 where the background is off. For observers (machine learning), not
        /// part of the PPU's state.
        /// </summary>
        public byte[] BackgroundTiles { get; } = new byte[32 * 30];

        /// <summary>
        /// The background palette (0-3) of each square in <see cref="BackgroundTiles"/>, sampled at the same dot; 0 where
        /// the background is off. For observers, not part of the PPU's state.
        /// </summary>
        public byte[] BackgroundPalettes { get; } = new byte[32 * 30];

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

        /// <summary>
        /// Gets whether sprites are switched on (PPUMASK bit 4).
        /// </summary>
        public bool IsShowingSprites => (this.Registers.PPUMASK.ReadInternal() & 0x10) != 0;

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

        /// <summary>
        /// Runs one PPU dot. The order within a dot follows the hardware: background shift registers shift (dots 2-257,
        /// 322-337) and reload (dots 9, 17, ... 257, 329, 337), the pixel is output (dots 1-256), then this dot's memory
        /// fetches and sprite evaluation happen. Rendering being enabled or disabled by a $2001 write only reaches the
        /// PPU's internal rendering signal 2 dots after the write.
        /// </summary>
        public int Step()
        {
            this.dotCount++;

            // A scanline is 341 dots (0-340); on odd frames, if rendering is enabled on dot 339 of the pre-render line,
            // dot 340 is skipped.
            if (++this.Cycle > 340 || (this.Cycle == 340 && this.skipDot))
            {
                if (this.Cycle == 340)
                {
                    this.SpriteHandler.OnDotSkipped();
                }

                this.skipDot = false;
                this.ScanLine++;
                this.Cycle = 0;

                if (this.ScanLine == 240)
                {
                    this.FrameNumber++;

                    // The fetches are over: the address bus shows v until rendering starts again.
                    this.rawMemoryMap.SetIdleBusAddress(this.InternalRegisters.v);
                }
                else if (this.ScanLine == 261)
                {
                    this.ScanLine = -1;

                    // A new frame starting with rendering enabled applies any pending OAM corruption.
                    if (this.renderingEnabled)
                    {
                        this.ApplyOAMCorruption();
                    }
                }
            }

            var cycle = this.Cycle;
            var scanLine = this.ScanLine;

            // Delayed register effects ($2001, $2006, $2007) are checked through one "next event" dot.
            var hasEvent = this.dotCount >= this.nextEventDot;
            if (hasEvent)
            {
                this.StepDelayedWrites();
            }

            var isRendering = this.renderingEnabled;

            // A $2001 change reaches the PPU in stages: the fetches see it first (above), the scroll updates (coarse X/Y
            // increments and the horizontal copy) one dot later, and the BG shift registers one dot after that.
            var isScrolling = this.wasRenderingEnabled;
            var isShifting = this.wasRenderingEnabledTwoDotsAgo;
            this.wasRenderingEnabledTwoDotsAgo = this.wasRenderingEnabled;
            this.wasRenderingEnabled = isRendering;

            if (scanLine == -1 && cycle == 339)
            {
                this.skipDot = isRendering && this.FrameNumber % 2 != 0;
            }

            // Post-render line and vertical blank (240-260).
            if (scanLine >= 240)
            {
                if (scanLine == 241 && cycle == 1)
                {
                    this.HandleVerticalBlankLines();
                }

                if (hasEvent)
                {
                    this.StepPPUDATA(false);
                }

                return 0;
            }

            // The pre-render line clears the sprite flags on dot 0 and VBlank on dot 1.
            if (scanLine == -1 && cycle <= 1)
            {
                if (cycle == 0)
                {
                    this.SpriteHandler.WasSprite0Hit = false;
                    this.SpriteHandler.WasSpriteOverflow = false;
                }
                else
                {
                    this.IsVBlank = false;
                }
            }

            // Dot 0 is idle.
            if (cycle == 0)
            {
                // ...for rendering, at least. The bus latches the pattern address register's address.
                if (isRendering)
                {
                    this.BackgroundHandler.LatchPatternAddress();
                }

                if (hasEvent)
                {
                    this.StepPPUDATA(isRendering);
                }

                return 0;
            }

            // While rendering, every dot from 1 to 340 is half of a fetch: odd dots latch an address (ALE), even dots read.
            // A $2007 read landing on an ALE dot holds the octal latch (see StepPPUDATA).
            if (hasEvent)
            {
                this.rawMemoryMap.IsLatchHeld = isRendering && (cycle & 1) == 1 && this.dotCount == this.pendingReadDot;
            }

            this.RenderDot(cycle, scanLine, isRendering, isScrolling, isShifting);
            if (hasEvent)
            {
                this.StepPPUDATA(isRendering);
            }

            return 0;
        }

        /// <summary>
        /// Applies $2001 and $2006 writes whose delay is over.
        /// </summary>
        private void StepDelayedWrites()
        {
            if (this.dotCount >= this.vramAddressApplyDot)
            {
                this.vramAddressApplyDot = long.MaxValue;
                this.InternalRegisters.v = this.pendingVRAMAddress;
                this.UpdateIdleBusAddress();
            }

            if (this.dotCount >= this.maskApplyDot)
            {
                this.maskApplyDot = long.MaxValue;
                if (this.renderingEnabled != this.pendingRenderingEnabled)
                {
                    this.renderingEnabled = this.pendingRenderingEnabled;
                    if (this.ScanLine < 240)
                    {
                        this.OnRenderingToggled(this.renderingEnabled);
                        this.UpdateIdleBusAddress();
                    }
                }
            }

            this.UpdateNextEventDot();
        }

        private void UpdateNextEventDot()
        {
            this.nextEventDot = Math.Min(
                Math.Min(Math.Min(this.maskApplyDot, this.vramAddressApplyDot), Math.Min(this.pendingReadLatchDot, this.pendingReadDot)),
                Math.Min(this.pendingWriteLatchDot, this.pendingWriteDot));
        }

        private void RenderDot(int cycle, int scanLine, bool isRendering, bool isScrolling, bool isShifting)
        {

            var background = this.BackgroundHandler;

            if (cycle <= 256)
            {
                // The BG shift registers follow rendering changes 2 dots after the fetches do.
                if (cycle >= 2 && isShifting)
                {
                    background.Shift();
                }

                if (isShifting && cycle >= 9 && (cycle & 0x07) == 1)
                {
                    background.Reload();
                }

                if (scanLine >= 0)
                {
                    this.DrawPixel(cycle - 1, scanLine, isRendering);
                }

                if (isRendering)
                {
                    background.Fetch(cycle);

                    if (scanLine >= 0)
                    {
                        this.SpriteHandler.Evaluate(this.PrimaryOAM, this.SecondaryOAM, scanLine, cycle);
                    }
                    else if (cycle == 63 || cycle == 255)
                    {
                        // The pre-render line doesn't evaluate sprites, but still clears the "OAM2 overflowed" flag.
                        this.SpriteHandler.ClearOAM2Overflow();
                    }
                }

                if (isScrolling && (cycle & 0x07) == 0)
                {
                    this.ScrollHandler.IncrementCoarseX();

                    if (cycle == 256)
                    {
                        this.ScrollHandler.IncrementCoarseY();
                    }
                }

                return;
            }

            if (cycle <= 320)
            {
                if (cycle == 257 && isShifting)
                {
                    background.Shift();
                    background.Reload();
                }

                if (isRendering)
                {
                    // OAMADDR is reset during sprite tile loading.
                    this.Registers.OAMADDR.WriteInternal(0);

                    // Each sprite slot takes 8 dots: garbage nametable and attribute fetches, then its pattern.
                    switch ((cycle - 257) & 0x07)
                    {
                        case 0:
                        case 1:
                        case 2:
                        case 3:
                            // Two garbage nametable fetches.
                            background.DummyNametableFetch(isLatchDot: (cycle & 1) == 1);
                            break;
                    }

                    this.SpriteHandler.FetchStep(this.SecondaryOAM, scanLine, cycle);
                }

                // The horizontal reset of v comes after dot 257's nametable address went on the bus.
                if (cycle == 257 && isScrolling)
                {
                    this.ScrollHandler.CopyHorizontalBits();
                }

                if (scanLine == -1 && isRendering && cycle >= 280 && cycle <= 304)
                {
                    this.ScrollHandler.CopyVerticalBits();
                }

                return;
            }

            if (cycle <= 336)
            {
                if (isShifting)
                {
                    if (cycle >= 322)
                    {
                        background.Shift();
                    }

                    if (cycle == 329)
                    {
                        background.Reload();
                    }
                }

                if (isRendering)
                {
                    this.SpriteHandler.IdleStep(this.SecondaryOAM, cycle);
                    background.Fetch(cycle);
                }

                if (isScrolling && (cycle == 328 || cycle == 336))
                {
                    this.ScrollHandler.IncrementCoarseX();
                }

                return;
            }

            if (!isRendering)
            {
                return;
            }

            this.SpriteHandler.IdleStep(this.SecondaryOAM, cycle);

            // Two dummy nametable fetches (337-338, 339-340); the read on 340 already has the attribute address's high bits.
            if (cycle == 340)
            {
                background.DummyAttributeFetch(isLatchDot: false);
            }
            else
            {
                background.DummyNametableFetch(isLatchDot: (cycle & 1) == 1);
            }

            if (cycle == 337 && isShifting)
            {
                background.Shift();
                background.Reload();
            }
            else if (cycle == 339)
            {
                this.SpriteHandler.StartCounting();
            }
        }

        /// <summary>
        /// A $2007 read is a PPU memory access of its own: it latches v's address 1 dot after the CPU's read (ALE) and
        /// reads into the read buffer 2 dots after that. While rendering, the fetches own the bus: the background's ALE
        /// wins, and the read takes whatever the fetch reads on that dot; a read landing on an ALE dot reads from the new
        /// address's high bits and the held octal latch, which the next fetch then reads from too.
        /// </summary>
        private void StepPPUDATA(bool isRendering)
        {
            var isFetching = isRendering && this.ScanLine < 240;
            if (this.dotCount == this.pendingReadLatchDot)
            {
                this.pendingReadLatchDot = long.MaxValue;
                if (!isFetching)
                {
                    this.rawMemoryMap.Latch(this.pendingReadAddress);
                }
            }

            if (this.dotCount == this.pendingReadDot)
            {
                this.pendingReadDot = long.MaxValue;
                this.MemoryMap.ReadBuffer = isFetching && (this.Cycle & 1) == 0
                    ? this.rawMemoryMap.LastReadValue
                    : this.rawMemoryMap.ReadLatched(this.rawMemoryMap.BusAddress);
                this.rawMemoryMap.IsLatchHeld = false;

                if (this.isPPUDATAIncrementPending)
                {
                    this.isPPUDATAIncrementPending = false;
                    this.IncrementVRAMAddress();
                }
            }

            if (this.dotCount == this.pendingWriteLatchDot)
            {
                this.pendingWriteLatchDot = long.MaxValue;
                this.pendingWriteAddress = this.InternalRegisters.v & 0x3FFF;
            }
            else if (this.dotCount == this.pendingWriteDot)
            {
                this.pendingWriteDot = long.MaxValue;
                this.MemoryMap.Write(this.pendingWriteAddress, this.pendingWriteValue);
                this.IncrementVRAMAddress();
            }

            this.UpdateNextEventDot();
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
            this.Registers.PPUMASK.AfterWriteAction = (address, value) =>
            {
                this.RegisterLatch = value;
                this.pendingRenderingEnabled = (value & 0x18) != 0;
                this.maskApplyDot = this.dotCount + MaskWriteDelay;
                this.UpdateNextEventDot();
            };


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

                // Palette reads are internal to the PPU; other reads move v on once their memory read is done.
                if (this.lastPPUDATAReadWasPalette)
                {
                    this.IncrementVRAMAddress();
                }
                else
                {
                    this.isPPUDATAIncrementPending = true;
                }
            };
            this.Registers.PPUDATA.AfterWriteAction = (_, value) =>
            {
                this.RegisterLatch = value;

                // Palette RAM is inside the PPU and is written at once. Other writes are memory accesses of their own:
                // v is latched a few dots later, then the write happens and v moves on (see StepPPUDATA).
                if ((this.InternalRegisters.v & 0x3FFF) >= 0x3F00)
                {
                    this.MemoryMap.Write(this.InternalRegisters.v, value);
                    this.IncrementVRAMAddress();
                    return;
                }

                this.pendingWriteValue = value;
                this.pendingWriteLatchDot = this.dotCount + ReadLatchDelay;
                this.pendingWriteDot = this.dotCount + ReadDelay;
                this.UpdateNextEventDot();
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

                // The read returns the buffer; the buffer itself is refilled a few dots later (see StepPPUDATA).
                this.pendingReadLatchDot = this.dotCount + ReadLatchDelay;
                this.pendingReadDot = this.dotCount + ReadDelay;
                this.pendingReadAddress = this.InternalRegisters.v & 0x3FFF;
                this.UpdateNextEventDot();

                return this.MemoryMap.ReadBuffer;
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

            this.Registers.OAMDATA.ReadByteInsteadAction = (_, value) => this.ReadOAMData();
            this.Registers.OAMDATA.AfterReadAction = (_, value) => this.RegisterLatch = value;
            this.Registers.OAMDATA.AfterWriteAction = (_, value) =>
            {
                this.RegisterLatch = value;

                byte oamADDR = this.Registers.OAMADDR.ReadInternal();

                // While rendering (pre-render and visible lines) a $2004 write doesn't reach OAM; it only bumps
                // OAMADDR to the next sprite (+4, then AND $FC).
                if (this.IsRenderingEnabled && this.ScanLine < 240)
                {
                    this.Registers.OAMADDR.WriteInternal((byte)((oamADDR + 4) & 0xFC));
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

        /// <summary>
        /// Outputs one pixel and clocks the sprite slots (dots 1-256 of visible lines).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void DrawPixel(int x, int y, bool isRendering)
        {
            var mask = this.Registers.PPUMASK.ReadInternal();
            var showBackground = (mask & 0x08) != 0 && (x >= 8 || (mask & 0x02) != 0);
            var showSprites = (mask & 0x10) != 0 && (x >= 8 || (mask & 0x04) != 0);

            byte backgroundIndex = isRendering && showBackground ? this.BackgroundHandler.GetPixelIndex() : (byte)0;
            if ((x & 7) == 4 && (y & 7) == 4)
            {
                int square = ((y >> 3) << 5) | (x >> 3);
                bool drawn = isRendering && showBackground;
                this.BackgroundTiles[square] = drawn ? this.BackgroundHandler.GetPixelTile() : (byte)0;
                this.BackgroundPalettes[square] = drawn ? this.BackgroundHandler.GetPixelPalette() : (byte)0;
            }

            this.SpriteHandler.ClockPixel(isRendering, out var spriteIndex, out var isBehindBackground, out var isSpriteZero);
            if (!showSprites)
            {
                spriteIndex = 0;
            }

            // Sprite 0 hit: opaque sprite 0 over an opaque background pixel, both layers shown there, never at x=255.
            if (isSpriteZero && spriteIndex != 0 && backgroundIndex != 0 && x != 255 && !this.SpriteHandler.WasSprite0Hit)
            {
                this.SpriteHandler.WasSprite0Hit = true;
            }

            int paletteAddress;
            if (isRendering)
            {
                var index = spriteIndex != 0 && (backgroundIndex == 0 || !isBehindBackground) ? spriteIndex : backgroundIndex;
                paletteAddress = 0x3F00 | index;
            }
            else
            {
                // With rendering off the PPU shows the backdrop, or the palette entry v points at if v is in palette RAM.
                var v = this.InternalRegisters.v & 0x3FFF;
                paletteAddress = v >= 0x3F00 ? v : 0x3F00;
            }

            var color = (byte)(this.rawMemoryMap.ReadPalette(paletteAddress) & 0x3F);
            this.ScreenData[(y * Constants.NTSCWidth) + x] = this.ApplyGrayScale(color);
        }

        // PPUMASK bit 0: grayscale keeps only the brightness column of the palette.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte ApplyGrayScale(byte color)
            => (this.Registers.PPUMASK.ReadInternal() & 0x01) != 0 ? (byte)(color & 0x30) : color;

        /// <summary>
        /// Writes a byte of OAM. Bits 2-4 of a sprite's attribute byte don't exist in OAM and read back as 0.
        /// </summary>
        public void WriteOAM(byte address, byte value)
            => this.PrimaryOAM[address] = (address & 0x03) == 0x02 ? (byte)(value & 0xE3) : value;

        /// <summary>
        /// $2007 accesses move v on by 1 or 32, except while rendering (pre-render and visible lines), when the PPU's own
        /// scroll counters do it instead: a coarse X and a fine Y increment.
        /// </summary>
        private void IncrementVRAMAddress()
        {
            if (this.IsRenderingEnabled && this.ScanLine < 240)
            {
                this.ScrollHandler.IncrementCoarseX();
                this.ScrollHandler.IncrementCoarseY();
            }
            else
            {
                this.InternalRegisters.v = (ushort)((this.InternalRegisters.v + (ushort)this.VRAMAddressIncrement) & 0x7FFF);
                this.UpdateIdleBusAddress();
            }
        }

        /// <summary>
        /// While the PPU isn't fetching (rendering disabled, or the post-render and VBlank lines), its address bus shows v,
        /// so changing v through $2006 or $2007 can toggle A12 (which cartridges like MMC3 count).
        /// </summary>
        private void UpdateIdleBusAddress()
        {
            if (!this.renderingEnabled || this.ScanLine >= 240)
            {
                this.rawMemoryMap.SetIdleBusAddress(this.InternalRegisters.v);
            }
        }

        /// <summary>
        /// Reads $2004. While rendering, the value comes from the sprite pipeline: $FF while secondary OAM is cleared
        /// (dots 1-64), the byte sprite evaluation last read or copied on dots 65-256, and the OAM2 byte being read on\r
        /// dots 257-340.
        /// </summary>
        private byte ReadOAMData()
        {
            if (this.IsRenderingEnabled && this.ScanLine < 240)
            {
                // The read overlaps the next dot, whose update of the OAM buffer it already sees.
                var cycle = this.Cycle + 1;
                var scanLine = this.ScanLine;
                if (cycle > 340)
                {
                    cycle = 0;
                    scanLine = scanLine == 239 ? 240 : scanLine + 1;
                }

                if (scanLine < 240 && (scanLine >= 0 || cycle >= 257 || cycle == 0))
                {
                    return this.SpriteHandler.PeekOAMBuffer(this.PrimaryOAM, this.SecondaryOAM, scanLine, cycle);
                }
            }

            return this.PrimaryOAM[this.Registers.OAMADDR.ReadInternal()];
        }

        private readonly PPURawMemoryMap rawMemoryMap;
        private readonly bool[] corruptOAMRows = new bool[32];

        /// <summary>
        /// Rendering switched on or off during the pre-render or a visible line. Switching it off flags the OAM row the
        /// sprite logic was addressing for corruption (and, during evaluation, moves OAMADDR on by 1); switching it back
        /// on copies OAM row 0 (bytes 0-7) over the flagged rows.
        /// </summary>
        private void OnRenderingToggled(bool isEnabled)
        {
            if (isEnabled)
            {
                this.ApplyOAMCorruption();
                return;
            }

            var cycle = this.Cycle;
            if (cycle < 64)
            {
                this.corruptOAMRows[cycle >> 1] = true;
            }
            else if (cycle >= 256 && cycle < 320)
            {
                var step = (cycle - 256) & 0x07;
                this.corruptOAMRows[(((cycle - 256) >> 3) * 4) + (step > 3 ? 3 : step)] = true;
            }

            if (cycle >= 65 && cycle <= 256)
            {
                var oamAddress = (byte)(this.Registers.OAMADDR.ReadInternal() + 1);
                this.Registers.OAMADDR.WriteInternal(oamAddress);
                this.SpriteHandler.SetEvaluationAddress(oamAddress);
            }
        }

        private void ApplyOAMCorruption()
        {
            for (int row = 0; row < this.corruptOAMRows.Length; row++)
            {
                if (!this.corruptOAMRows[row])
                {
                    continue;
                }

                this.corruptOAMRows[row] = false;
                if (row > 0)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        this.PrimaryOAM[(row * 8) + i] = this.PrimaryOAM[i];
                    }
                }
            }
        }

        private bool preventVBlank;
        private bool skipDot;
        private bool renderingEnabled;
        private bool pendingRenderingEnabled;
        private long maskApplyDot = long.MaxValue;

        /// <summary>
        /// Dots between a $2001 write and rendering being enabled or disabled inside the PPU (2 is the shortest delay
        /// measured on hardware; it puts the odd-frame skip where blargg's even/odd timing test expects it).
        /// </summary>
        private const int MaskWriteDelay = 2;

        private bool isPPUDATAIncrementPending;
        private long nextEventDot = long.MaxValue;
        private long pendingWriteLatchDot = long.MaxValue;
        private long pendingWriteDot = long.MaxValue;
        private int pendingWriteAddress;
        private byte pendingWriteValue;
        private bool wasRenderingEnabled;
        private bool wasRenderingEnabledTwoDotsAgo;
        private ushort pendingVRAMAddress;
        private long vramAddressApplyDot = long.MaxValue;

        /// <summary>
        /// Dots between the second $2006 write and v taking the new address (AccuracyCoin's Hybrid Addresses test).
        /// </summary>
        private const int VRAMAddressWriteDelay = 3;
        private long pendingReadLatchDot = long.MaxValue;
        private long pendingReadDot = long.MaxValue;
        private int pendingReadAddress;

        /// <summary>
        /// Dots from a $2007 read to its ALE (address latch) and to its memory read, counted from where this emulator's
        /// CPU access lands (AccuracyCoin's $2007 Stress test: the buffer takes the value of the fetch on that dot).
        /// </summary>
        private const int ReadLatchDelay = 3;
        private const int ReadDelay = 5;
        private long dotCount;

        /// <summary>
        /// Gets the number of PPU dots run since power-on.
        /// </summary>
        public long DotCount => this.dotCount;
        private long lastPPUDATAReadDot = long.MinValue / 2;
        private bool wasPPUDATAReadIgnored;
        private bool lastPPUDATAReadWasPalette;

        private void HandleVerticalBlankLines()
        {
            // A $2002 read one clock earlier stops the flag (and NMI) for this frame.
            if (this.preventVBlank)
            {
                this.preventVBlank = false;
                return;
            }

            // Raises the NMI line if NMI is enabled.
            this.IsVBlank = true;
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
                // The second write copies t to v a few dots later.
                this.InternalRegisters.t = (ushort)((this.InternalRegisters.t & 0xFF00) | value);
                this.pendingVRAMAddress = this.InternalRegisters.t;
                this.vramAddressApplyDot = this.dotCount + VRAMAddressWriteDelay;
                this.UpdateNextEventDot();
            }

            this.InternalRegisters.w = !this.InternalRegisters.w;
        }

        public void PowerOff()
        {
        }

        /// <summary>
        /// Writes the PPU's state for a save state: registers, v/t/x/w, scanline and dot, delayed register effects, the
        /// background and sprite pipelines, OAM, palette RAM and the picture drawn so far. Pattern tables and nametables
        /// are the cartridge's (the mapper saves them).
        /// </summary>
        /// <param name="writer">Where to write.</param>
        /// <param name="lastFrame">The last finished frame the console shows; while the PPU is outside the visible lines
        /// it usually matches the picture being drawn, which is then stored only once.</param>
        public void SaveState(StateWriter writer, ReadOnlySpan<byte> lastFrame)
        {
            writer.BeginSection("RP2C02");

            var registers = this.Registers;
            writer.Write(registers.PPUCTRL.ReadInternal());
            writer.Write(registers.PPUMASK.ReadInternal());
            writer.Write(registers.PPUSTATUS.ReadInternal());
            writer.Write(registers.OAMADDR.ReadInternal());
            writer.Write(registers.OAMDATA.ReadInternal());
            writer.Write(registers.PPUSCROLL.ReadInternal());
            writer.Write(registers.PPUADDR.ReadInternal());
            writer.Write(registers.PPUDATA.ReadInternal());
            writer.Write(registers.OAMDMA.ReadInternal());

            writer.Write(this.InternalRegisters.v);
            writer.Write(this.InternalRegisters.t);
            writer.Write(this.InternalRegisters.x);
            writer.Write(this.InternalRegisters.w);
            writer.Write(this.ScrollHandler.FineXScroll);

            writer.Write(this.registerLatch);
            writer.WriteLongs(this.latchBitRefreshFrame);

            writer.Write(this.ScanLine);
            writer.Write(this.Cycle);
            writer.Write(this.FrameNumber);
            writer.Write(this.dotCount);

            writer.Write(this.preventVBlank);
            writer.Write(this.skipDot);
            writer.Write(this.renderingEnabled);
            writer.Write(this.pendingRenderingEnabled);
            writer.Write(this.maskApplyDot);
            writer.Write(this.isPPUDATAIncrementPending);
            writer.Write(this.nextEventDot);
            writer.Write(this.pendingWriteLatchDot);
            writer.Write(this.pendingWriteDot);
            writer.Write(this.pendingWriteAddress);
            writer.Write(this.pendingWriteValue);
            writer.Write(this.wasRenderingEnabled);
            writer.Write(this.wasRenderingEnabledTwoDotsAgo);
            writer.Write(this.pendingVRAMAddress);
            writer.Write(this.vramAddressApplyDot);
            writer.Write(this.pendingReadLatchDot);
            writer.Write(this.pendingReadDot);
            writer.Write(this.pendingReadAddress);
            writer.Write(this.lastPPUDATAReadDot);
            writer.Write(this.wasPPUDATAReadIgnored);
            writer.Write(this.lastPPUDATAReadWasPalette);
            writer.WriteBools(this.corruptOAMRows);

            writer.WriteBytes(this.PrimaryOAM.Data);
            writer.WriteBytes(this.SecondaryOAM.Data);

            this.rawMemoryMap.SaveState(writer);
            this.BackgroundHandler.SaveState(writer);
            this.SpriteHandler.SaveState(writer);

            var isSameAsLastFrame = this.ScreenData.AsSpan().SequenceEqual(lastFrame);
            writer.Write(isSameAsLastFrame);
            if (!isSameAsLastFrame)
            {
                writer.WriteBytes(this.ScreenData);
            }
        }

        /// <summary>
        /// Restores the state written by <see cref="SaveState"/>. The PPU must be powered on (its register handlers set).
        /// </summary>
        public void LoadState(ref StateReader reader, ReadOnlySpan<byte> lastFrame)
        {
            reader.BeginSection("RP2C02");

            // Raw register values only: writing through the registers would run their side effects.
            var registers = this.Registers;
            registers.PPUCTRL.WriteInternal(reader.ReadByte());
            registers.PPUMASK.WriteInternal(reader.ReadByte());
            registers.PPUSTATUS.WriteInternal(reader.ReadByte());
            registers.OAMADDR.WriteInternal(reader.ReadByte());
            registers.OAMDATA.WriteInternal(reader.ReadByte());
            registers.PPUSCROLL.WriteInternal(reader.ReadUInt16());
            registers.PPUADDR.WriteInternal(reader.ReadByte());
            registers.PPUDATA.WriteInternal(reader.ReadByte());
            registers.OAMDMA.WriteInternal(reader.ReadByte());

            this.InternalRegisters.v = reader.ReadUInt16();
            this.InternalRegisters.t = reader.ReadUInt16();
            this.InternalRegisters.x = reader.ReadByte();
            this.InternalRegisters.w = reader.ReadBool();
            this.ScrollHandler.FineXScroll = reader.ReadInt32();

            this.registerLatch = reader.ReadByte();
            reader.ReadLongs(this.latchBitRefreshFrame);

            this.ScanLine = reader.ReadInt32();
            this.Cycle = reader.ReadInt32();
            this.FrameNumber = reader.ReadInt64();
            this.dotCount = reader.ReadInt64();

            this.preventVBlank = reader.ReadBool();
            this.skipDot = reader.ReadBool();
            this.renderingEnabled = reader.ReadBool();
            this.pendingRenderingEnabled = reader.ReadBool();
            this.maskApplyDot = reader.ReadInt64();
            this.isPPUDATAIncrementPending = reader.ReadBool();
            this.nextEventDot = reader.ReadInt64();
            this.pendingWriteLatchDot = reader.ReadInt64();
            this.pendingWriteDot = reader.ReadInt64();
            this.pendingWriteAddress = reader.ReadInt32();
            this.pendingWriteValue = reader.ReadByte();
            this.wasRenderingEnabled = reader.ReadBool();
            this.wasRenderingEnabledTwoDotsAgo = reader.ReadBool();
            this.pendingVRAMAddress = reader.ReadUInt16();
            this.vramAddressApplyDot = reader.ReadInt64();
            this.pendingReadLatchDot = reader.ReadInt64();
            this.pendingReadDot = reader.ReadInt64();
            this.pendingReadAddress = reader.ReadInt32();
            this.lastPPUDATAReadDot = reader.ReadInt64();
            this.wasPPUDATAReadIgnored = reader.ReadBool();
            this.lastPPUDATAReadWasPalette = reader.ReadBool();
            reader.ReadBools(this.corruptOAMRows);

            reader.ReadBytes(this.PrimaryOAM.Data);
            reader.ReadBytes(this.SecondaryOAM.Data);

            this.rawMemoryMap.LoadState(ref reader);
            this.BackgroundHandler.LoadState(ref reader);
            this.SpriteHandler.LoadState(ref reader);

            if (reader.ReadBool())
            {
                lastFrame.CopyTo(this.ScreenData);
            }
            else
            {
                reader.ReadBytes(this.ScreenData);
            }
        }
    }
}
