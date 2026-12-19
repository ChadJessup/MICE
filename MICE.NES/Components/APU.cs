using MICE.Common.SaveStates;
using System;

namespace MICE.Nintendo.Components
{
    /// <summary>
    /// The 2A03's APU: length counters, the frame counter with its IRQ, $4015 status, and the DMC's sample fetching (DMA)
    /// and IRQ, which games and test ROMs use for timing. The channels' sound output is in APU.Audio.cs.
    /// Steps once per CPU cycle. Timings follow https://www.nesdev.org/wiki/APU and Mesen's behavior for edge cases.
    /// </summary>
    public partial class APU
    {
        private static class Constants
        {
            public static readonly byte[] LengthTable =
            {
                10, 254, 20, 2, 40, 4, 80, 6, 160, 8, 60, 10, 14, 12, 26, 14,
                12, 16, 24, 18, 48, 20, 96, 22, 192, 24, 72, 26, 16, 28, 32, 30,
            };

            // NTSC DMC rates, in CPU cycles per output bit.
            public static readonly ushort[] DMCRates =
            {
                428, 380, 340, 320, 286, 254, 226, 214, 190, 160, 142, 128, 106, 84, 72, 54,
            };

            // Frame counter step times in CPU cycles, for the 4-step and 5-step modes.
            public static readonly int[][] StepCycles =
            {
                new[] { 7457, 14913, 22371, 29828, 29829, 29830 },
                new[] { 7457, 14913, 22371, 29829, 37281, 37282 },
            };

            // Which steps clock the length counters (half frames).
            public static readonly bool[][] HalfFrameSteps =
            {
                new[] { false, true, false, false, true, false },
                new[] { false, true, false, false, true, false },
            };

            // Which steps clock the envelopes and the triangle's linear counter (quarter frames).
            public static readonly bool[][] QuarterFrameSteps =
            {
                new[] { true, true, true, false, true, false },
                new[] { true, true, true, false, true, false },
            };
        }

        private sealed class LengthCounter
        {
            public bool Enabled;
            public bool Halt;
            public int Counter;

            private bool newHalt;
            private int reloadValue;
            private int previousCounter;

            public void SetHalt(bool halt) => this.newHalt = halt;

            public void SaveState(StateWriter writer)
            {
                writer.Write(this.Enabled);
                writer.Write(this.Halt);
                writer.Write(this.Counter);
                writer.Write(this.newHalt);
                writer.Write(this.reloadValue);
                writer.Write(this.previousCounter);
            }

            public void LoadState(ref StateReader reader)
            {
                this.Enabled = reader.ReadBool();
                this.Halt = reader.ReadBool();
                this.Counter = reader.ReadInt32();
                this.newHalt = reader.ReadBool();
                this.reloadValue = reader.ReadInt32();
                this.previousCounter = reader.ReadInt32();
            }

            public void Load(int index)
            {
                if (this.Enabled)
                {
                    this.reloadValue = Constants.LengthTable[index];
                    this.previousCounter = this.Counter;
                }
            }

            public void SetEnabled(bool enabled)
            {
                this.Enabled = enabled;
                if (!enabled)
                {
                    this.Counter = 0;
                }
            }

            public void Clock()
            {
                if (this.Counter > 0 && !this.Halt)
                {
                    this.Counter--;
                }
            }

            // A reload written on the same cycle the counter is clocked is ignored if the counter was non-zero,
            // and a halt flag change takes effect after that cycle's clock.
            public void EndCycle()
            {
                if (this.reloadValue != 0)
                {
                    if (this.Counter == this.previousCounter)
                    {
                        this.Counter = this.reloadValue;
                    }

                    this.reloadValue = 0;
                }

                this.Halt = this.newHalt;
            }

            public void Reset(bool isSoftReset)
            {
                // A reset disables the channel ($4015 = 0) but leaves its halt flag as it was.
                if (!isSoftReset)
                {
                    this.Halt = false;
                    this.newHalt = false;
                }

                this.Enabled = false;
                this.Counter = 0;
                this.reloadValue = 0;
                this.previousCounter = 0;
            }
        }

        // Pulse 1, pulse 2, triangle, noise.
        private readonly LengthCounter[] lengthCounters =
        {
            new LengthCounter(), new LengthCounter(), new LengthCounter(), new LengthCounter(),
        };

        // Frame counter.
        private int frameMode;
        private int frameStep;
        private int frameCycle;
        private bool isFrameIRQInhibited;
        private bool isFrameIRQClearPending;
        private int pendingFrameValue = -1;
        private int frameWriteDelay;
        private int blockFrameTick;
        private byte lastFrameValue;

        // DMC.
        private bool dmcIRQEnabled;
        private bool dmcLoop;
        private int dmcPeriod;
        private int dmcTimer;
        private ushort dmcSampleAddress;
        private ushort dmcSampleLength;
        private ushort dmcCurrentAddress;
        private int dmcBytesRemaining;
        private bool dmcBufferEmpty = true;
        private int dmcBitsRemaining = 8;
        private int dmcTransferStartDelay;

        public APU()
        {
            this.CPUCycle = () => this.Cycle;
            this.Reset(isSoftReset: false);
        }

        /// <summary>
        /// Gets the number of CPU cycles the APU has run.
        /// </summary>
        public long Cycle { get; private set; }

        /// <summary>
        /// Gets or sets a function returning the CPU cycle a register write happens on; some write delays depend on whether
        /// it is odd or even. Defaults to the APU's own cycle count.
        /// </summary>
        public Func<long> CPUCycle { get; set; }

        public bool FrameIRQ { get; private set; }
        public bool DMCIRQ { get; private set; }

        /// <summary>
        /// Gets the state of the APU's IRQ output (frame counter or DMC).
        /// </summary>
        public bool IRQLine => (this.FrameIRQ && !this.isFrameIRQInhibited) || this.DMCIRQ;

        /// <summary>
        /// Gets a value indicating whether the DMC wants a sample byte fetched (a DMC DMA).
        /// </summary>
        public bool IsDMCDMAPending { get; private set; }

        /// <summary>
        /// Gets a value indicating whether the pending DMC DMA is a "load" (started by enabling the DMC in $4015, which
        /// halts the CPU on a get cycle) rather than a "reload" (the sample buffer emptied, which halts on a put cycle).
        /// </summary>
        public bool IsDMCLoadDMA { get; private set; }

        /// <summary>
        /// Gets the address the DMC fetches its next sample byte from.
        /// </summary>
        public ushort DMCAddress => this.dmcCurrentAddress;

        public void Reset(bool isSoftReset)
        {
            foreach (var counter in this.lengthCounters)
            {
                counter.Reset(isSoftReset);
            }

            // After power or reset the APU acts as if $4017 was written (with $00 at power; the old mode survives a reset).
            if (!isSoftReset)
            {
                this.frameMode = 0;
                this.lastFrameValue = 0;
            }

            this.frameStep = 0;
            this.frameCycle = 0;
            this.isFrameIRQInhibited = false;
            this.pendingFrameValue = this.frameMode == 1 ? 0x80 : 0x00;
            this.frameWriteDelay = 3;
            this.blockFrameTick = 0;
            this.FrameIRQ = false;

            this.dmcIRQEnabled = false;
            this.dmcLoop = false;
            this.dmcPeriod = Constants.DMCRates[0] - 1;
            this.dmcTimer = this.dmcPeriod;
            this.dmcBytesRemaining = 0;
            this.dmcBufferEmpty = true;
            this.dmcBitsRemaining = 8;
            this.dmcTransferStartDelay = 0;
            this.IsDMCDMAPending = false;
            this.DMCIRQ = false;

            if (!isSoftReset)
            {
                this.dmcSampleAddress = 0xC000;
                this.dmcSampleLength = 1;
            }

            this.ResetAudio(isSoftReset);
        }

        /// <summary>
        /// Runs one CPU cycle.
        /// </summary>
        public void Step()
        {
            this.Cycle++;

            // A $4015 read clears the frame IRQ flag when the APU next goes from a "put" cycle to a "get" cycle.
            if (this.isFrameIRQClearPending && (this.CPUCycle() & 1) == 0)
            {
                this.isFrameIRQClearPending = false;
                this.FrameIRQ = false;
            }

            this.StepFrameCounter();
            this.StepDMC();

            if (this.isAudioEnabled)
            {
                this.StepAudio();
            }

            for (int i = 0; i < this.lengthCounters.Length; i++)
            {
                this.lengthCounters[i].EndCycle();
            }
        }

        private void StepFrameCounter()
        {
            this.frameCycle++;

            if (this.frameCycle >= Constants.StepCycles[this.frameMode][this.frameStep])
            {
                // The 4-step mode raises the IRQ flag on its last 3 steps. With IRQs inhibited the flag is still raised on
                // the first 2 of them (it reads back as set), cleared on the last, and never reaches the IRQ line.
                if (this.frameMode == 0 && this.frameStep >= 3)
                {
                    this.FrameIRQ = !this.isFrameIRQInhibited || this.frameStep < 5;
                }

                if (Constants.QuarterFrameSteps[this.frameMode][this.frameStep] && this.blockFrameTick == 0)
                {
                    this.ClockQuarterFrameAudio();
                }

                if (Constants.HalfFrameSteps[this.frameMode][this.frameStep] && this.blockFrameTick == 0)
                {
                    this.ClockHalfFrame();
                    this.blockFrameTick = 2;
                }

                this.frameStep++;
                if (this.frameStep == 6)
                {
                    this.frameStep = 0;
                    this.frameCycle = 0;
                }
            }

            // A $4017 write takes effect 3 or 4 cycles later; the 5-step mode clocks a half frame straight away.
            if (this.pendingFrameValue >= 0 && --this.frameWriteDelay == 0)
            {
                this.frameMode = (this.pendingFrameValue & 0x80) != 0 ? 1 : 0;
                this.frameStep = 0;
                this.frameCycle = 0;
                this.pendingFrameValue = -1;

                if (this.frameMode == 1 && this.blockFrameTick == 0)
                {
                    this.ClockQuarterFrameAudio();
                    this.ClockHalfFrame();
                    this.blockFrameTick = 2;
                }
            }

            if (this.blockFrameTick > 0)
            {
                this.blockFrameTick--;
            }
        }

        private void ClockHalfFrame()
        {
            for (int i = 0; i < this.lengthCounters.Length; i++)
            {
                this.lengthCounters[i].Clock();
            }

            this.ClockHalfFrameAudio();
        }

        private void StepDMC()
        {
            if (this.dmcTransferStartDelay > 0 && --this.dmcTransferStartDelay == 0)
            {
                this.StartDMCTransfer(isLoad: true);
            }

            if (--this.dmcTimer >= 0)
            {
                return;
            }

            this.dmcTimer = this.dmcPeriod;
            this.ClockDMCOutput();

            // One output bit per timer period; after 8 bits a new byte comes from the sample buffer.
            if (--this.dmcBitsRemaining == 0)
            {
                this.dmcBitsRemaining = 8;
                this.StartDMCOutputCycle(hasSample: !this.dmcBufferEmpty);

                if (!this.dmcBufferEmpty)
                {
                    this.dmcBufferEmpty = true;

                    // If a $4015 restart is still in its start delay, that load DMA does the fetch, not this reload.
                    if (this.dmcTransferStartDelay == 0)
                    {
                        this.StartDMCTransfer(isLoad: false);
                    }
                }
            }
        }

        private void StartDMCTransfer(bool isLoad)
        {
            if (this.dmcBufferEmpty && this.dmcBytesRemaining > 0 && !this.IsDMCDMAPending)
            {
                this.IsDMCDMAPending = true;
                this.IsDMCLoadDMA = isLoad;
                this.IsDMCDMAAborted = false;
            }
            else if (this.isDMCAbortPending && !isLoad && !this.IsDMCDMAPending)
            {
                // Playback was stopped just before this reload: the DMA still starts, and is aborted after its halt.
                this.IsDMCDMAPending = true;
                this.IsDMCLoadDMA = false;
                this.IsDMCDMAAborted = true;
            }

            this.isDMCAbortPending = false;
        }

        /// <summary>
        /// Gets a value indicating whether the pending DMC DMA is one that's aborted after its halt cycle.
        /// </summary>
        public bool IsDMCDMAAborted { get; private set; }

        /// <summary>
        /// Drops an aborted DMC DMA once it has had its halt cycle (or couldn't halt).
        /// </summary>
        public void CancelDMCDMA()
        {
            this.IsDMCDMAPending = false;
            this.IsDMCDMAAborted = false;
        }

        private bool isDMCAbortPending;


        /// <summary>
        /// Delivers the byte fetched by a DMC DMA.
        /// </summary>
        public void SetDMCSample(byte value)
        {
            this.IsDMCDMAPending = false;

            if (this.dmcBytesRemaining == 0)
            {
                return;
            }

            this.dmcBufferEmpty = false;
            this.dmcSampleBuffer = value;

            this.dmcCurrentAddress = this.dmcCurrentAddress == 0xFFFF ? (ushort)0x8000 : (ushort)(this.dmcCurrentAddress + 1);

            if (--this.dmcBytesRemaining == 0)
            {
                if (this.dmcLoop)
                {
                    this.RestartSample();
                }
                else
                {
                    // The sample just ended. If that's right before a reload would be scheduled, the reload DMA still
                    // starts and is aborted after its halt (an "implicit" abort).
                    if (this.dmcBitsRemaining == 1 && this.dmcTimer + 1 <= 2)
                    {
                        this.isDMCAbortPending = true;
                    }

                    if (this.dmcIRQEnabled)
                    {
                        this.DMCIRQ = true;
                    }
                }
            }
        }


        private void RestartSample()
        {
            this.dmcCurrentAddress = this.dmcSampleAddress;
            this.dmcBytesRemaining = this.dmcSampleLength;
        }

        /// <summary>
        /// Reads $4015. Reading clears the frame IRQ flag.
        /// </summary>
        public byte ReadStatus(byte openBus)
        {
            byte status = (byte)(openBus & 0x20);

            for (int i = 0; i < this.lengthCounters.Length; i++)
            {
                if (this.lengthCounters[i].Counter > 0)
                {
                    status |= (byte)(1 << i);
                }
            }

            if (this.dmcBytesRemaining > 0)
            {
                status |= 0x10;
            }

            if (this.FrameIRQ)
            {
                status |= 0x40;
            }

            if (this.DMCIRQ)
            {
                status |= 0x80;
            }

            this.isFrameIRQClearPending = true;

            return status;
        }

        /// <summary>
        /// Writes an APU register ($4000-$4013, $4015, $4017).
        /// </summary>
        public void Write(int address, byte value)
        {
            if (address <= 0x4013)
            {
                this.WriteAudio(address, value);
            }

            switch (address)
            {
                case 0x4000:
                case 0x4004:
                    this.lengthCounters[(address - 0x4000) / 4].SetHalt((value & 0x20) != 0);
                    break;
                case 0x4008:
                    this.lengthCounters[2].SetHalt((value & 0x80) != 0);
                    break;
                case 0x400C:
                    this.lengthCounters[3].SetHalt((value & 0x20) != 0);
                    break;
                case 0x4003:
                case 0x4007:
                case 0x400B:
                case 0x400F:
                    this.lengthCounters[(address - 0x4003) / 4].Load(value >> 3);
                    break;
                case 0x4010:
                    {
                        this.dmcIRQEnabled = (value & 0x80) != 0;
                        this.dmcLoop = (value & 0x40) != 0;

                        // The timer runs on APU cycles (2 CPU cycles). A write in the same APU cycle as a reload, i.e. the
                        // CPU cycle right after our reload, still changes the value it reloaded with.
                        var newPeriod = Constants.DMCRates[value & 0x0F] - 1;
                        if (this.dmcTimer == this.dmcPeriod && this.dmcTimer != newPeriod)
                        {
                            this.dmcTimer = newPeriod;
                        }

                        this.dmcPeriod = newPeriod;
                    }

                    if (!this.dmcIRQEnabled)
                    {
                        this.DMCIRQ = false;
                    }

                    break;
                case 0x4012:
                    this.dmcSampleAddress = (ushort)(0xC000 + (value * 64));
                    break;
                case 0x4013:
                    this.dmcSampleLength = (ushort)((value * 16) + 1);
                    break;
                case 0x4015:
                    for (int i = 0; i < this.lengthCounters.Length; i++)
                    {
                        this.lengthCounters[i].SetEnabled((value & (1 << i)) != 0);
                    }

                    this.DMCIRQ = false;

                    if ((value & 0x10) == 0)
                    {
                        // Stopping playback in the APU cycle before a reload DMA would be scheduled doesn't stop that DMA
                        // from starting: it's aborted after its halt cycle.
                        if (this.dmcBytesRemaining > 0 && this.dmcBitsRemaining == 1 && !this.dmcBufferEmpty)
                        {
                            // That's the reload falling on this CPU cycle or the next (2 or 3 cycles before its halt).
                            var cyclesToReload = this.dmcTimer + 1;
                            if (cyclesToReload <= 2)
                            {
                                this.isDMCAbortPending = true;
                            }
                        }

                        this.dmcBytesRemaining = 0;
                    }
                    else if (this.dmcBytesRemaining == 0)
                    {
                        this.RestartSample();

                        // The first fetch starts 2 or 3 cycles after the write, depending on the cycle's parity.
                        this.dmcTransferStartDelay = (this.CPUCycle() & 1) == 0 ? 2 : 3;
                    }

                    break;
                case 0x4017:
                    this.lastFrameValue = value;
                    this.pendingFrameValue = value;
                    this.frameWriteDelay = (this.CPUCycle() & 1) == 1 ? 4 : 3;
                    this.isFrameIRQInhibited = (value & 0x40) != 0;
                    if (this.isFrameIRQInhibited)
                    {
                        this.FrameIRQ = false;
                    }

                    break;
            }
        }
    }
}
