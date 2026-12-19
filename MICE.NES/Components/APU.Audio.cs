using MICE.Common.SaveStates;
using System;

namespace MICE.Nintendo.Components
{
    /// <summary>
    /// The APU's sound: two pulse channels, triangle, noise and the DMC's output level, mixed like the hardware's resistor
    /// network (https://www.nesdev.org/wiki/APU_Mixer) and averaged down to the host's sample rate. The timing side of the
    /// APU (frame counter, length counters, DMC fetches) lives in APU.cs; this only listens to it. Off until a front end
    /// sets <see cref="IsAudioEnabled"/>, so test runs don't pay for it.
    /// </summary>
    public partial class APU
    {
        private static class AudioConstants
        {
            public const double CPUFrequency = 1789773.0;

            // Brings typical game music to around -18 dBFS without clipping loud passages.
            public const float OutputGain = 3.0f;

            public static readonly byte[][] DutyTable =
            {
                new byte[] { 0, 1, 0, 0, 0, 0, 0, 0 },
                new byte[] { 0, 1, 1, 0, 0, 0, 0, 0 },
                new byte[] { 0, 1, 1, 1, 1, 0, 0, 0 },
                new byte[] { 1, 0, 0, 1, 1, 1, 1, 1 },
            };

            public static readonly byte[] TriangleTable =
            {
                15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0,
                0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
            };

            // NTSC noise periods, in CPU cycles.
            public static readonly ushort[] NoisePeriods =
            {
                4, 8, 16, 32, 64, 96, 128, 160, 202, 254, 380, 508, 762, 1016, 2034, 4068,
            };

            // The mixer's non-linear curves, as lookup tables.
            public static readonly float[] PulseMix = BuildPulseMix();
            public static readonly float[] TNDMix = BuildTNDMix();

            private static float[] BuildPulseMix()
            {
                var table = new float[31];
                for (int i = 1; i < table.Length; i++)
                {
                    table[i] = (float)(95.52 / ((8128.0 / i) + 100.0));
                }

                return table;
            }

            // Indexed by 3 * triangle + 2 * noise + DMC, the usual approximation of the three-input curve.
            private static float[] BuildTNDMix()
            {
                var table = new float[203];
                for (int i = 1; i < table.Length; i++)
                {
                    table[i] = (float)(163.67 / ((24329.0 / i) + 100.0));
                }

                return table;
            }
        }

        private sealed class Envelope
        {
            public bool Start;
            public bool Loop;
            public bool Constant;
            public int Volume;
            private int divider;
            private int decay;

            public void Write(byte value)
            {
                this.Loop = (value & 0x20) != 0;
                this.Constant = (value & 0x10) != 0;
                this.Volume = value & 0x0F;
            }

            public void SaveState(StateWriter writer)
            {
                writer.Write(this.Start);
                writer.Write(this.Loop);
                writer.Write(this.Constant);
                writer.Write(this.Volume);
                writer.Write(this.divider);
                writer.Write(this.decay);
            }

            public void LoadState(ref StateReader reader)
            {
                this.Start = reader.ReadBool();
                this.Loop = reader.ReadBool();
                this.Constant = reader.ReadBool();
                this.Volume = reader.ReadInt32();
                this.divider = reader.ReadInt32();
                this.decay = reader.ReadInt32();
            }

            public void Clock()
            {
                if (this.Start)
                {
                    this.Start = false;
                    this.decay = 15;
                    this.divider = this.Volume;
                    return;
                }

                if (this.divider > 0)
                {
                    this.divider--;
                    return;
                }

                this.divider = this.Volume;
                if (this.decay > 0)
                {
                    this.decay--;
                }
                else if (this.Loop)
                {
                    this.decay = 15;
                }
            }

            public int Output => this.Constant ? this.Volume : this.decay;
        }

        private sealed class Pulse
        {
            public readonly Envelope Envelope = new Envelope();
            private readonly bool isPulse1;
            private int duty;
            private int sequence;
            public int Period;
            private int timer;

            private bool sweepEnabled;
            private int sweepPeriod;
            private bool sweepNegate;
            private int sweepShift;
            private bool sweepReload;
            private int sweepDivider;

            public Pulse(bool isPulse1) => this.isPulse1 = isPulse1;

            public void SaveState(StateWriter writer)
            {
                this.Envelope.SaveState(writer);
                writer.Write(this.duty);
                writer.Write(this.sequence);
                writer.Write(this.Period);
                writer.Write(this.timer);
                writer.Write(this.sweepEnabled);
                writer.Write(this.sweepPeriod);
                writer.Write(this.sweepNegate);
                writer.Write(this.sweepShift);
                writer.Write(this.sweepReload);
                writer.Write(this.sweepDivider);
            }

            public void LoadState(ref StateReader reader)
            {
                this.Envelope.LoadState(ref reader);
                this.duty = reader.ReadInt32();
                this.sequence = reader.ReadInt32();
                this.Period = reader.ReadInt32();
                this.timer = reader.ReadInt32();
                this.sweepEnabled = reader.ReadBool();
                this.sweepPeriod = reader.ReadInt32();
                this.sweepNegate = reader.ReadBool();
                this.sweepShift = reader.ReadInt32();
                this.sweepReload = reader.ReadBool();
                this.sweepDivider = reader.ReadInt32();
            }

            public void WriteControl(byte value)
            {
                this.duty = value >> 6;
                this.Envelope.Write(value);
            }

            public void WriteSweep(byte value)
            {
                this.sweepEnabled = (value & 0x80) != 0;
                this.sweepPeriod = (value >> 4) & 0x07;
                this.sweepNegate = (value & 0x08) != 0;
                this.sweepShift = value & 0x07;
                this.sweepReload = true;
            }

            public void WriteTimerLow(byte value) => this.Period = (this.Period & 0x700) | value;

            public void WriteTimerHigh(byte value)
            {
                this.Period = (this.Period & 0xFF) | ((value & 0x07) << 8);
                this.sequence = 0;
                this.Envelope.Start = true;
            }

            // Clocked every APU cycle (2 CPU cycles). Returns true when the waveform moved on a step.
            public bool ClockTimer()
            {
                if (this.timer == 0)
                {
                    this.timer = this.Period;
                    this.sequence = (this.sequence + 1) & 7;
                    return true;
                }

                this.timer--;
                return false;
            }

            private int TargetPeriod
            {
                get
                {
                    var change = this.Period >> this.sweepShift;
                    if (!this.sweepNegate)
                    {
                        return this.Period + change;
                    }

                    // Pulse 1 negates with ones' complement, pulse 2 with two's complement.
                    return this.Period - change - (this.isPulse1 ? 1 : 0);
                }
            }

            private bool IsMuted => this.Period < 8 || this.TargetPeriod > 0x7FF;

            public void ClockSweep()
            {
                if (this.sweepDivider == 0 && this.sweepEnabled && this.sweepShift > 0 && !this.IsMuted)
                {
                    this.Period = Math.Max(0, this.TargetPeriod);
                }

                if (this.sweepDivider == 0 || this.sweepReload)
                {
                    this.sweepDivider = this.sweepPeriod;
                    this.sweepReload = false;
                }
                else
                {
                    this.sweepDivider--;
                }
            }

            public int Output(bool hasLength)
                => hasLength && !this.IsMuted && AudioConstants.DutyTable[this.duty][this.sequence] != 0 ? this.Envelope.Output : 0;
        }

        private readonly Pulse pulse1 = new Pulse(isPulse1: true);
        private readonly Pulse pulse2 = new Pulse(isPulse1: false);

        // Triangle.
        private int trianglePeriod;
        private int triangleTimer;
        private int triangleSequence;
        private bool triangleControl;
        private int triangleLinearReload;
        private int triangleLinearCounter;
        private bool triangleLinearReloadFlag;

        // Noise.
        private readonly Envelope noiseEnvelope = new Envelope();
        private bool noiseMode;
        private int noisePeriod = AudioConstants.NoisePeriods[0];
        private int noiseTimer;
        private int noiseShift = 1;

        // DMC output unit (the timing and fetching are in APU.cs).
        private int dmcOutputLevel;
        private int dmcShiftRegister;
        private bool dmcSilence = true;
        private byte dmcSampleBuffer;

        // Resampling: CPU-rate output averaged over each host sample, then the hardware's high-pass filters.
        private bool isAudioEnabled;
        private int sampleRate = 48000;
        private double cyclesPerSample = AudioConstants.CPUFrequency / 48000;
        private double sampleCycleCount;
        private float sampleSum;
        private int sampleSumCount;
        private float highPass1Previous;
        private float highPass1Output;
        private float highPass2Previous;
        private float highPass2Output;
        private float highPass1Alpha = HighPassAlpha(90, 48000);
        private float highPass2Alpha = HighPassAlpha(440, 48000);
        private bool isOddAPUCycle;

        // A first-order high-pass filter's coefficient for a cutoff frequency at a sample rate.
        private static float HighPassAlpha(double cutoff, int sampleRate)
        {
            var rc = 1.0 / (2 * Math.PI * cutoff);
            var dt = 1.0 / sampleRate;
            return (float)(rc / (rc + dt));
        }

        // The cartridge's sound chip, if it has one, mixed in with the APU channels.
        private MICE.Nintendo.Mappers.IExpansionAudio? expansionAudio;

        /// <summary>
        /// Gets or sets the cartridge's sound chip (VRC6, Sunsoft 5B, Namco 163, MMC5), mixed into the output; null for none.
        /// </summary>
        public MICE.Nintendo.Mappers.IExpansionAudio? ExpansionAudio
        {
            get => this.expansionAudio;
            set => this.expansionAudio = value;
        }

        // The mix only changes when a channel's output does: it's recomputed then, and every 4 cycles anyway to pick up
        // length counter changes (made in APU.cs).
        private float currentMix;
        private bool isMixDirty = true;
        private int mixRefreshCounter;

        private readonly float[] sampleBuffer = new float[16384];
        private int sampleReadIndex;
        private int sampleWriteIndex;
        private int sampleCount;

        /// <summary>
        /// Gets or sets whether the APU generates sound. Off by default (it costs time every CPU cycle).
        /// </summary>
        public bool IsAudioEnabled
        {
            get => this.isAudioEnabled;
            set => this.isAudioEnabled = value;
        }

        /// <summary>
        /// Gets or sets the rate samples are produced at (default 48000 Hz).
        /// </summary>
        public int SampleRate
        {
            get => this.sampleRate;
            set
            {
                this.sampleRate = value;
                this.cyclesPerSample = AudioConstants.CPUFrequency / value;
                this.highPass1Alpha = HighPassAlpha(90, value);
                this.highPass2Alpha = HighPassAlpha(440, value);
            }
        }

        /// <summary>
        /// Gets the number of samples waiting to be read.
        /// </summary>
        public int AvailableSamples => this.sampleCount;

        /// <summary>
        /// Moves waiting samples (mono, -1..1) into <paramref name="destination"/>.
        /// </summary>
        /// <returns>The number of samples written.</returns>
        public int ReadSamples(Span<float> destination)
        {
            var count = Math.Min(destination.Length, this.sampleCount);
            for (int i = 0; i < count; i++)
            {
                destination[i] = this.sampleBuffer[this.sampleReadIndex];
                this.sampleReadIndex = (this.sampleReadIndex + 1) & (this.sampleBuffer.Length - 1);
            }

            this.sampleCount -= count;
            return count;
        }

        private void ResetAudio(bool isSoftReset)
        {
            this.triangleLinearCounter = 0;
            this.noiseShift = 1;
            this.dmcSilence = true;

            if (!isSoftReset)
            {
                this.dmcOutputLevel = 0;
            }
        }

        private void WriteAudio(int address, byte value)
        {
            this.isMixDirty = true;
            switch (address)
            {
                case 0x4000: this.pulse1.WriteControl(value); break;
                case 0x4001: this.pulse1.WriteSweep(value); break;
                case 0x4002: this.pulse1.WriteTimerLow(value); break;
                case 0x4003: this.pulse1.WriteTimerHigh(value); break;
                case 0x4004: this.pulse2.WriteControl(value); break;
                case 0x4005: this.pulse2.WriteSweep(value); break;
                case 0x4006: this.pulse2.WriteTimerLow(value); break;
                case 0x4007: this.pulse2.WriteTimerHigh(value); break;
                case 0x4008:
                    this.triangleControl = (value & 0x80) != 0;
                    this.triangleLinearReload = value & 0x7F;
                    break;
                case 0x400A: this.trianglePeriod = (this.trianglePeriod & 0x700) | value; break;
                case 0x400B:
                    this.trianglePeriod = (this.trianglePeriod & 0xFF) | ((value & 0x07) << 8);
                    this.triangleLinearReloadFlag = true;
                    break;
                case 0x400C: this.noiseEnvelope.Write(value); break;
                case 0x400E:
                    this.noiseMode = (value & 0x80) != 0;
                    this.noisePeriod = AudioConstants.NoisePeriods[value & 0x0F];
                    break;
                case 0x400F: this.noiseEnvelope.Start = true; break;
                case 0x4011: this.dmcOutputLevel = value & 0x7F; break;
            }
        }

        // Envelopes and the triangle's linear counter.
        private void ClockQuarterFrameAudio()
        {
            this.isMixDirty = true;
            this.pulse1.Envelope.Clock();
            this.pulse2.Envelope.Clock();
            this.noiseEnvelope.Clock();

            if (this.triangleLinearReloadFlag)
            {
                this.triangleLinearCounter = this.triangleLinearReload;
            }
            else if (this.triangleLinearCounter > 0)
            {
                this.triangleLinearCounter--;
            }

            if (!this.triangleControl)
            {
                this.triangleLinearReloadFlag = false;
            }
        }

        // Sweep units (the length counters are clocked in APU.cs).
        private void ClockHalfFrameAudio()
        {
            this.isMixDirty = true;
            this.pulse1.ClockSweep();
            this.pulse2.ClockSweep();
        }

        // The DMC's output unit, on each timer clock (before APU.cs counts the bit).
        private void ClockDMCOutput()
        {
            this.isMixDirty = true;
            if (!this.dmcSilence)
            {
                if ((this.dmcShiftRegister & 1) != 0)
                {
                    if (this.dmcOutputLevel <= 125)
                    {
                        this.dmcOutputLevel += 2;
                    }
                }
                else if (this.dmcOutputLevel >= 2)
                {
                    this.dmcOutputLevel -= 2;
                }
            }

            this.dmcShiftRegister >>= 1;
        }

        // A new 8-bit output cycle: the shift register takes the sample buffer, or the unit goes silent if it's empty.
        private void StartDMCOutputCycle(bool hasSample)
        {
            this.dmcSilence = !hasSample;
            if (hasSample)
            {
                this.dmcShiftRegister = this.dmcSampleBuffer;
            }
        }

        private void StepAudio()
        {
            // Pulse timers run at the APU rate (every other CPU cycle); triangle and noise at the CPU rate.
            var isChanged = this.isMixDirty || (++this.mixRefreshCounter & 3) == 0;

            this.isOddAPUCycle = !this.isOddAPUCycle;
            if (this.isOddAPUCycle)
            {
                isChanged |= this.pulse1.ClockTimer();
                isChanged |= this.pulse2.ClockTimer();
            }

            if (this.triangleTimer == 0)
            {
                this.triangleTimer = this.trianglePeriod;
                if (this.triangleLinearCounter > 0 && this.lengthCounters[2].Counter > 0)
                {
                    this.triangleSequence = (this.triangleSequence + 1) & 31;
                    isChanged = true;
                }
            }
            else
            {
                this.triangleTimer--;
            }

            if (this.noiseTimer == 0)
            {
                this.noiseTimer = this.noisePeriod - 1;
                var feedback = (this.noiseShift ^ (this.noiseShift >> (this.noiseMode ? 6 : 1))) & 1;
                this.noiseShift = (this.noiseShift >> 1) | (feedback << 14);
                isChanged = true;
            }
            else
            {
                this.noiseTimer--;
            }

            if (isChanged)
            {
                this.currentMix = this.Mix();
                this.isMixDirty = false;
            }

            this.sampleSum += this.expansionAudio == null ? this.currentMix : this.currentMix + this.expansionAudio.Output;
            this.sampleSumCount++;

            if (++this.sampleCycleCount >= this.cyclesPerSample)
            {
                this.sampleCycleCount -= this.cyclesPerSample;
                this.EmitSample((float)(this.sampleSum / this.sampleSumCount));
                this.sampleSum = 0;
                this.sampleSumCount = 0;
            }
        }

        private float Mix()
        {
            var pulse = this.pulse1.Output(this.lengthCounters[0].Counter > 0) + this.pulse2.Output(this.lengthCounters[1].Counter > 0);

            // A triangle period below 2 is ultrasonic: real hardware outputs a blur that averages to the middle.
            var triangle = this.trianglePeriod < 2 ? 7 : AudioConstants.TriangleTable[this.triangleSequence];
            var noise = (this.noiseShift & 1) == 0 && this.lengthCounters[3].Counter > 0 ? this.noiseEnvelope.Output : 0;

            return AudioConstants.PulseMix[pulse] + AudioConstants.TNDMix[(3 * triangle) + (2 * noise) + this.dmcOutputLevel];
        }

        private void EmitSample(float value)
        {
            // The NES's output filters: two high-passes (about 90 Hz and 440 Hz) take the DC offset out.
            this.highPass1Output = (this.highPass1Alpha * this.highPass1Output) + value - this.highPass1Previous;
            this.highPass1Previous = value;
            this.highPass2Output = (this.highPass2Alpha * this.highPass2Output) + this.highPass1Output - this.highPass2Previous;
            this.highPass2Previous = this.highPass1Output;

            var sample = Math.Clamp(this.highPass2Output * AudioConstants.OutputGain, -1f, 1f);

            // When nobody reads, the oldest samples are dropped.
            if (this.sampleCount == this.sampleBuffer.Length)
            {
                this.sampleReadIndex = (this.sampleReadIndex + 1) & (this.sampleBuffer.Length - 1);
                this.sampleCount--;
            }

            this.sampleBuffer[this.sampleWriteIndex] = sample;
            this.sampleWriteIndex = (this.sampleWriteIndex + 1) & (this.sampleBuffer.Length - 1);
            this.sampleCount++;
        }
    }
}
