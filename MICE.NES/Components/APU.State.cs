using MICE.Common.SaveStates;

namespace MICE.Nintendo.Components
{
    /// <summary>
    /// Save states for the APU: the length counters, frame counter, DMC and every channel, plus the output filters and
    /// mixing state so sound carries on without a click. Host settings (whether audio is on, the sample rate) aren't part
    /// of the state, and samples waiting to be read are dropped on load.
    /// </summary>
    public partial class APU
    {
        public void SaveState(StateWriter writer)
        {
            writer.BeginSection("APU");

            writer.Write(this.Cycle);
            foreach (var counter in this.lengthCounters)
            {
                counter.SaveState(writer);
            }

            // Frame counter.
            writer.Write(this.frameMode);
            writer.Write(this.frameStep);
            writer.Write(this.frameCycle);
            writer.Write(this.isFrameIRQInhibited);
            writer.Write(this.isFrameIRQClearPending);
            writer.Write(this.pendingFrameValue);
            writer.Write(this.frameWriteDelay);
            writer.Write(this.blockFrameTick);
            writer.Write(this.lastFrameValue);
            writer.Write(this.FrameIRQ);

            // DMC.
            writer.Write(this.dmcIRQEnabled);
            writer.Write(this.dmcLoop);
            writer.Write(this.dmcPeriod);
            writer.Write(this.dmcTimer);
            writer.Write(this.dmcSampleAddress);
            writer.Write(this.dmcSampleLength);
            writer.Write(this.dmcCurrentAddress);
            writer.Write(this.dmcBytesRemaining);
            writer.Write(this.dmcBufferEmpty);
            writer.Write(this.dmcBitsRemaining);
            writer.Write(this.dmcTransferStartDelay);
            writer.Write(this.DMCIRQ);
            writer.Write(this.IsDMCDMAPending);
            writer.Write(this.IsDMCLoadDMA);
            writer.Write(this.IsDMCDMAAborted);
            writer.Write(this.isDMCAbortPending);

            // Channels.
            this.pulse1.SaveState(writer);
            this.pulse2.SaveState(writer);

            writer.Write(this.trianglePeriod);
            writer.Write(this.triangleTimer);
            writer.Write(this.triangleSequence);
            writer.Write(this.triangleControl);
            writer.Write(this.triangleLinearReload);
            writer.Write(this.triangleLinearCounter);
            writer.Write(this.triangleLinearReloadFlag);

            this.noiseEnvelope.SaveState(writer);
            writer.Write(this.noiseMode);
            writer.Write(this.noisePeriod);
            writer.Write(this.noiseTimer);
            writer.Write(this.noiseShift);

            writer.Write(this.dmcOutputLevel);
            writer.Write(this.dmcShiftRegister);
            writer.Write(this.dmcSilence);
            writer.Write(this.dmcSampleBuffer);

            // Output: sample averaging, filters and mix.
            writer.Write(this.isOddAPUCycle);
            writer.Write(this.sampleCycleCount);
            writer.Write(this.sampleSum);
            writer.Write(this.sampleSumCount);
            writer.Write(this.highPass1Previous);
            writer.Write(this.highPass1Output);
            writer.Write(this.highPass2Previous);
            writer.Write(this.highPass2Output);
            writer.Write(this.currentMix);
            writer.Write(this.isMixDirty);
            writer.Write(this.mixRefreshCounter);
        }

        public void LoadState(ref StateReader reader)
        {
            reader.BeginSection("APU");

            this.Cycle = reader.ReadInt64();
            foreach (var counter in this.lengthCounters)
            {
                counter.LoadState(ref reader);
            }

            this.frameMode = reader.ReadInt32();
            this.frameStep = reader.ReadInt32();
            this.frameCycle = reader.ReadInt32();
            this.isFrameIRQInhibited = reader.ReadBool();
            this.isFrameIRQClearPending = reader.ReadBool();
            this.pendingFrameValue = reader.ReadInt32();
            this.frameWriteDelay = reader.ReadInt32();
            this.blockFrameTick = reader.ReadInt32();
            this.lastFrameValue = reader.ReadByte();
            this.FrameIRQ = reader.ReadBool();

            this.dmcIRQEnabled = reader.ReadBool();
            this.dmcLoop = reader.ReadBool();
            this.dmcPeriod = reader.ReadInt32();
            this.dmcTimer = reader.ReadInt32();
            this.dmcSampleAddress = reader.ReadUInt16();
            this.dmcSampleLength = reader.ReadUInt16();
            this.dmcCurrentAddress = reader.ReadUInt16();
            this.dmcBytesRemaining = reader.ReadInt32();
            this.dmcBufferEmpty = reader.ReadBool();
            this.dmcBitsRemaining = reader.ReadInt32();
            this.dmcTransferStartDelay = reader.ReadInt32();
            this.DMCIRQ = reader.ReadBool();
            this.IsDMCDMAPending = reader.ReadBool();
            this.IsDMCLoadDMA = reader.ReadBool();
            this.IsDMCDMAAborted = reader.ReadBool();
            this.isDMCAbortPending = reader.ReadBool();

            this.pulse1.LoadState(ref reader);
            this.pulse2.LoadState(ref reader);

            this.trianglePeriod = reader.ReadInt32();
            this.triangleTimer = reader.ReadInt32();
            this.triangleSequence = reader.ReadInt32();
            this.triangleControl = reader.ReadBool();
            this.triangleLinearReload = reader.ReadInt32();
            this.triangleLinearCounter = reader.ReadInt32();
            this.triangleLinearReloadFlag = reader.ReadBool();

            this.noiseEnvelope.LoadState(ref reader);
            this.noiseMode = reader.ReadBool();
            this.noisePeriod = reader.ReadInt32();
            this.noiseTimer = reader.ReadInt32();
            this.noiseShift = reader.ReadInt32();

            this.dmcOutputLevel = reader.ReadInt32();
            this.dmcShiftRegister = reader.ReadInt32();
            this.dmcSilence = reader.ReadBool();
            this.dmcSampleBuffer = reader.ReadByte();

            this.isOddAPUCycle = reader.ReadBool();
            this.sampleCycleCount = reader.ReadDouble();
            this.sampleSum = reader.ReadSingle();
            this.sampleSumCount = reader.ReadInt32();
            this.highPass1Previous = reader.ReadSingle();
            this.highPass1Output = reader.ReadSingle();
            this.highPass2Previous = reader.ReadSingle();
            this.highPass2Output = reader.ReadSingle();
            this.currentMix = reader.ReadSingle();
            this.isMixDirty = reader.ReadBool();
            this.mixRefreshCounter = reader.ReadInt32();

            // Samples produced before the load belong to the timeline that was left.
            this.sampleReadIndex = 0;
            this.sampleWriteIndex = 0;
            this.sampleCount = 0;
        }
    }
}
