using MICE.Common.SaveStates;

// Save states for the banked mappers that have registers of their own (BankedMapper saves the PRG/CHR/nametable windows,
// PRG-RAM, nametable RAM and CHR-RAM they all share), and for the IRQ counters, EEPROMs and sound chips they use.
// Each pair must read back exactly what it writes, in the same order. BNROM, ColorDreams, ContraFunction16, Irem74HC161
// and TaitoTC0190 keep all their state in BankedMapper's windows, so they need nothing here.
namespace MICE.Nintendo.Mappers
{
    public partial class BandaiFCG
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.Write(this.isIRQEnabled);
            writer.Write(this.irqCounter);
            writer.Write(this.irqLatch);

            writer.Write(this.eeprom != null);
            this.eeprom?.SaveState(writer);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.isIRQEnabled = reader.ReadBool();
            this.irqCounter = reader.ReadInt32();
            this.irqLatch = reader.ReadInt32();

            if (reader.ReadBool() != (this.eeprom != null))
            {
                throw new System.IO.InvalidDataException("Save state's EEPROM doesn't match this cartridge.");
            }

            this.eeprom?.LoadState(ref reader);
        }
    }

    public sealed partial class EEPROM24C02
    {
        // The EEPROM's bytes are the cartridge's SRAM, which the mapper saves.
        public void SaveState(StateWriter writer)
        {
            writer.BeginSection("EEPROM24C02");
            writer.Write((int)this.state);
            writer.Write((int)this.stateAfterAck);
            writer.Write(this.bitCount);
            writer.Write(this.shiftRegister);
            writer.Write(this.address);
            writer.Write(this.previousSCL);
            writer.Write(this.previousSDA);
            writer.Write(this.Output);
        }

        public void LoadState(ref StateReader reader)
        {
            reader.BeginSection("EEPROM24C02");
            this.state = (State)reader.ReadInt32();
            this.stateAfterAck = (State)reader.ReadInt32();
            this.bitCount = reader.ReadInt32();
            this.shiftRegister = reader.ReadInt32();
            this.address = reader.ReadInt32();
            this.previousSCL = reader.ReadBool();
            this.previousSDA = reader.ReadBool();
            this.Output = reader.ReadBool();
        }
    }

    public partial class Camerica
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.Write(this.hasMirroringControl);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.hasMirroringControl = reader.ReadBool();
        }
    }

    public partial class FrontFareast
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.Write(this.isAlternateMode);
            writer.Write(this.isIRQEnabled);
            writer.Write(this.irqCounter);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.isAlternateMode = reader.ReadBool();
            this.isIRQEnabled = reader.ReadBool();
            this.irqCounter = reader.ReadInt32();
        }
    }

    public partial class HKSF3
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.Write(this.isIRQEnabled);
            writer.Write(this.irqCounter);
            writer.Write(this.a12LowSinceDot);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.isIRQEnabled = reader.ReadBool();
            this.irqCounter = reader.ReadInt32();
            this.a12LowSinceDot = reader.ReadInt64();
        }
    }

    public partial class IremG101
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.Write(this.programBank0);
            writer.Write(this.isProgramMode1);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.programBank0 = reader.ReadInt32();
            this.isProgramMode1 = reader.ReadBool();
        }
    }

    public partial class IremH3001
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.Write(this.isIRQEnabled);
            writer.Write(this.irqCounter);
            writer.Write(this.irqReloadValue);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.isIRQEnabled = reader.ReadBool();
            this.irqCounter = reader.ReadInt32();
            this.irqReloadValue = reader.ReadInt32();
        }
    }

    public partial class JalecoSS88006
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.WriteInts(this.programBanks);
            writer.WriteInts(this.characterBanks);
            writer.Write(this.irqReloadValue);
            writer.Write(this.irqCounter);
            writer.Write(this.irqCounterMask);
            writer.Write(this.isIRQEnabled);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            reader.ReadInts(this.programBanks);
            reader.ReadInts(this.characterBanks);
            this.irqReloadValue = reader.ReadInt32();
            this.irqCounter = reader.ReadInt32();
            this.irqCounterMask = reader.ReadInt32();
            this.isIRQEnabled = reader.ReadBool();
        }
    }

    public partial class MMC2
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            for (int half = 0; half < 2; half++)
            {
                writer.Write(this.characterBanks[half, 0]);
                writer.Write(this.characterBanks[half, 1]);
            }

            writer.WriteInts(this.latches);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            for (int half = 0; half < 2; half++)
            {
                this.characterBanks[half, 0] = reader.ReadInt32();
                this.characterBanks[half, 1] = reader.ReadInt32();
            }

            reader.ReadInts(this.latches);
        }
    }

    public partial class MMC5
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.BeginSection("MMC5");
            writer.WriteBytes(this.exRAM);

            writer.Write(this.programMode);
            writer.WriteInts(this.programRegisters);
            writer.Write(this.programRAMProtect1);
            writer.Write(this.programRAMProtect2);
            writer.WriteBools(this.isWindowRAM);
            writer.WriteInts(this.windowOffsets);

            writer.Write(this.characterMode);
            writer.WriteInts(this.characterRegisters);
            writer.Write(this.characterUpperBits);
            writer.Write(this.wasBSetWrittenLast);
            writer.WriteInts(this.characterOffsetsA);
            writer.WriteInts(this.characterOffsetsB);

            writer.Write(this.exRAMMode);
            writer.Write(this.nametableMapping);
            writer.Write(this.fillTile);
            writer.Write(this.fillAttribute);

            writer.Write(this.splitControl);
            writer.Write(this.splitScroll);
            writer.Write(this.splitBank);

            writer.Write(this.isLargeSprites);
            writer.Write(this.isRenderingEnabled);

            writer.Write(this.lastPPUReadAddress);
            writer.Write(this.sameReadCount);
            writer.Write(this.cyclesSincePPURead);
            writer.Write(this.isInFrame);
            writer.Write(this.scanlineCounter);
            writer.Write(this.irqScanline);
            writer.Write(this.isIRQEnabled);
            writer.Write(this.isIRQPending);

            writer.Write(this.extendedAttribute);
            writer.Write(this.isSplitTile);
            writer.Write(this.splitTileY);
            writer.Write(this.splitTileIndex);
            writer.Write(this.splitColumn);

            writer.Write(this.multiplicand);
            writer.Write(this.multiplier);

            this.audio.SaveState(writer);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            reader.BeginSection("MMC5");
            reader.ReadBytes(this.exRAM);

            this.programMode = reader.ReadInt32();
            reader.ReadInts(this.programRegisters);
            this.programRAMProtect1 = reader.ReadInt32();
            this.programRAMProtect2 = reader.ReadInt32();
            reader.ReadBools(this.isWindowRAM);
            reader.ReadInts(this.windowOffsets);

            this.characterMode = reader.ReadInt32();
            reader.ReadInts(this.characterRegisters);
            this.characterUpperBits = reader.ReadInt32();
            this.wasBSetWrittenLast = reader.ReadBool();
            reader.ReadInts(this.characterOffsetsA);
            reader.ReadInts(this.characterOffsetsB);

            this.exRAMMode = reader.ReadInt32();
            this.nametableMapping = reader.ReadInt32();
            this.fillTile = reader.ReadByte();
            this.fillAttribute = reader.ReadByte();

            this.splitControl = reader.ReadInt32();
            this.splitScroll = reader.ReadInt32();
            this.splitBank = reader.ReadInt32();

            this.isLargeSprites = reader.ReadBool();
            this.isRenderingEnabled = reader.ReadBool();

            this.lastPPUReadAddress = reader.ReadInt32();
            this.sameReadCount = reader.ReadInt32();
            this.cyclesSincePPURead = reader.ReadInt32();
            this.isInFrame = reader.ReadBool();
            this.scanlineCounter = reader.ReadInt32();
            this.irqScanline = reader.ReadInt32();
            this.isIRQEnabled = reader.ReadBool();
            this.isIRQPending = reader.ReadBool();

            this.extendedAttribute = reader.ReadByte();
            this.isSplitTile = reader.ReadBool();
            this.splitTileY = reader.ReadInt32();
            this.splitTileIndex = reader.ReadByte();
            this.splitColumn = reader.ReadInt32();

            this.multiplicand = reader.ReadInt32();
            this.multiplier = reader.ReadInt32();

            this.audio.LoadState(ref reader);
        }
    }

    public sealed partial class MMC5Audio
    {
        public void SaveState(StateWriter writer)
        {
            writer.BeginSection("MMC5Audio");
            this.pulse1.SaveState(writer);
            this.pulse2.SaveState(writer);
            writer.Write(this.isOddCycle);
            writer.Write(this.frameCounter);
            writer.Write(this.isPCMReadMode);
            writer.Write(this.isPCMIRQEnabled);
            writer.Write(this.isPCMIRQPending);
            writer.Write(this.pcm);
        }

        public void LoadState(ref StateReader reader)
        {
            reader.BeginSection("MMC5Audio");
            this.pulse1.LoadState(ref reader);
            this.pulse2.LoadState(ref reader);
            this.isOddCycle = reader.ReadBool();
            this.frameCounter = reader.ReadInt32();
            this.isPCMReadMode = reader.ReadBool();
            this.isPCMIRQEnabled = reader.ReadBool();
            this.isPCMIRQPending = reader.ReadBool();
            this.pcm = reader.ReadByte();
        }

        private sealed partial class Pulse
        {
            public void SaveState(StateWriter writer)
            {
                writer.Write(this.IsEnabled);
                writer.Write(this.LengthCounter);
                writer.Write(this.isLengthHalted);
                writer.Write(this.isConstantVolume);
                writer.Write(this.volume);
                writer.Write(this.duty);
                writer.Write(this.period);
                writer.Write(this.timer);
                writer.Write(this.sequence);
                writer.Write(this.isEnvelopeStarted);
                writer.Write(this.envelopeDivider);
                writer.Write(this.envelopeDecay);
            }

            public void LoadState(ref StateReader reader)
            {
                this.IsEnabled = reader.ReadBool();
                this.LengthCounter = reader.ReadInt32();
                this.isLengthHalted = reader.ReadBool();
                this.isConstantVolume = reader.ReadBool();
                this.volume = reader.ReadInt32();
                this.duty = reader.ReadInt32();
                this.period = reader.ReadInt32();
                this.timer = reader.ReadInt32();
                this.sequence = reader.ReadInt32();
                this.isEnvelopeStarted = reader.ReadBool();
                this.envelopeDivider = reader.ReadInt32();
                this.envelopeDecay = reader.ReadInt32();
            }
        }
    }

    public partial class Namco163
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.WriteInts(this.characterRegisters);
            writer.Write(this.characterRAMDisable);
            writer.Write(this.irqCounter);
            writer.Write(this.isIRQEnabled);
            this.audio.SaveState(writer);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            reader.ReadInts(this.characterRegisters);
            this.characterRAMDisable = reader.ReadInt32();
            this.irqCounter = reader.ReadInt32();
            this.isIRQEnabled = reader.ReadBool();
            this.audio.LoadState(ref reader);
        }
    }

    public sealed partial class Namco163Audio
    {
        public void SaveState(StateWriter writer)
        {
            writer.BeginSection("Namco163Audio");
            writer.WriteBytes(this.ram);
            writer.WriteInts(this.channelOutputs);
            writer.Write(this.address);
            writer.Write(this.isAutoIncrement);
            writer.Write(this.cycleCounter);
            writer.Write(this.currentChannel);
            writer.Write(this.IsDisabled);
        }

        public void LoadState(ref StateReader reader)
        {
            reader.BeginSection("Namco163Audio");
            reader.ReadBytes(this.ram);
            reader.ReadInts(this.channelOutputs);
            this.address = reader.ReadInt32();
            this.isAutoIncrement = reader.ReadBool();
            this.cycleCounter = reader.ReadInt32();
            this.currentChannel = reader.ReadInt32();
            this.IsDisabled = reader.ReadBool();
        }
    }

    public partial class RAMBO1
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.WriteInts(this.registers);
            writer.Write(this.bankSelect);
            writer.Write(this.irqLatch);
            writer.Write(this.irqCounter);
            writer.Write(this.isIRQReloadPending);
            writer.Write(this.isIRQEnabled);
            writer.Write(this.isCPUCycleMode);
            writer.Write(this.cpuCyclePrescaler);
            writer.Write(this.irqDelay);
            writer.Write(this.a12LowSinceDot);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            reader.ReadInts(this.registers);
            this.bankSelect = reader.ReadInt32();
            this.irqLatch = reader.ReadInt32();
            this.irqCounter = reader.ReadInt32();
            this.isIRQReloadPending = reader.ReadBool();
            this.isIRQEnabled = reader.ReadBool();
            this.isCPUCycleMode = reader.ReadBool();
            this.cpuCyclePrescaler = reader.ReadInt32();
            this.irqDelay = reader.ReadInt32();
            this.a12LowSinceDot = reader.ReadInt64();
        }
    }

    public partial class Sunsoft3
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.Write(this.isIRQEnabled);
            writer.Write(this.isLowByteNext);
            writer.Write(this.irqCounter);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.isIRQEnabled = reader.ReadBool();
            this.isLowByteNext = reader.ReadBool();
            this.irqCounter = reader.ReadInt32();
        }
    }

    public partial class Sunsoft4
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.WriteInts(this.nametableBanks);
            writer.Write(this.mirroring);
            writer.Write(this.isNametableROM);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            reader.ReadInts(this.nametableBanks);
            this.mirroring = reader.ReadInt32();
            this.isNametableROM = reader.ReadBool();
        }
    }

    public partial class SunsoftFME7
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            writer.Write(this.command);
            writer.Write(this.isIRQEnabled);
            writer.Write(this.isCounterEnabled);
            writer.Write(this.irqCounter);
            this.audio.SaveState(writer);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.command = reader.ReadInt32();
            this.isIRQEnabled = reader.ReadBool();
            this.isCounterEnabled = reader.ReadBool();
            this.irqCounter = reader.ReadInt32();
            this.audio.LoadState(ref reader);
        }
    }

    public sealed partial class Sunsoft5BAudio
    {
        public void SaveState(StateWriter writer)
        {
            writer.BeginSection("Sunsoft5BAudio");
            writer.WriteBytes(this.registers);
            writer.Write(this.selectedRegister);
            writer.WriteInts(this.toneTimers);
            writer.WriteBools(this.toneOutputs);
            writer.Write(this.noiseTimer);
            writer.Write(this.noiseShift);
            writer.Write(this.envelopeTimer);
            writer.Write(this.envelopeStep);
            writer.Write(this.isEnvelopeHeld);
            writer.Write(this.isEnvelopeDescending);
            writer.Write(this.prescaler);
        }

        public void LoadState(ref StateReader reader)
        {
            reader.BeginSection("Sunsoft5BAudio");
            reader.ReadBytes(this.registers);
            this.selectedRegister = reader.ReadInt32();
            reader.ReadInts(this.toneTimers);
            reader.ReadBools(this.toneOutputs);
            this.noiseTimer = reader.ReadInt32();
            this.noiseShift = reader.ReadInt32();
            this.envelopeTimer = reader.ReadInt32();
            this.envelopeStep = reader.ReadInt32();
            this.isEnvelopeHeld = reader.ReadBool();
            this.isEnvelopeDescending = reader.ReadBool();
            this.prescaler = reader.ReadInt32();
        }
    }

    public partial class VRC2And4
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            this.irq.SaveState(writer);
            writer.WriteInts(this.characterBanks);
            writer.Write(this.programBank0);
            writer.Write(this.isProgramSwapMode);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.irq.LoadState(ref reader);
            reader.ReadInts(this.characterBanks);
            this.programBank0 = reader.ReadInt32();
            this.isProgramSwapMode = reader.ReadBool();
        }
    }

    public partial class VRC6
    {
        public override void SaveState(StateWriter writer)
        {
            base.SaveState(writer);
            this.irq.SaveState(writer);
            writer.WriteInts(this.characterRegisters);
            writer.Write(this.bankingMode);
            this.audio.SaveState(writer);
        }

        public override void LoadState(ref StateReader reader)
        {
            base.LoadState(ref reader);
            this.irq.LoadState(ref reader);
            reader.ReadInts(this.characterRegisters);
            this.bankingMode = reader.ReadInt32();
            this.audio.LoadState(ref reader);
        }
    }

    public sealed partial class VRC6Audio
    {
        public void SaveState(StateWriter writer)
        {
            writer.BeginSection("VRC6Audio");
            this.pulse1.SaveState(writer);
            this.pulse2.SaveState(writer);
            writer.Write(this.sawRate);
            writer.Write(this.sawPeriod);
            writer.Write(this.isSawEnabled);
            writer.Write(this.sawTimer);
            writer.Write(this.sawStep);
            writer.Write(this.sawAccumulator);
            writer.Write(this.isHalted);
            writer.Write(this.frequencyShift);
        }

        public void LoadState(ref StateReader reader)
        {
            reader.BeginSection("VRC6Audio");
            this.pulse1.LoadState(ref reader);
            this.pulse2.LoadState(ref reader);
            this.sawRate = reader.ReadInt32();
            this.sawPeriod = reader.ReadInt32();
            this.isSawEnabled = reader.ReadBool();
            this.sawTimer = reader.ReadInt32();
            this.sawStep = reader.ReadInt32();
            this.sawAccumulator = reader.ReadInt32();
            this.isHalted = reader.ReadBool();
            this.frequencyShift = reader.ReadInt32();
        }

        private sealed partial class Pulse
        {
            public void SaveState(StateWriter writer)
            {
                writer.Write(this.Volume);
                writer.Write(this.Duty);
                writer.Write(this.IsConstant);
                writer.Write(this.Period);
                writer.Write(this.IsEnabled);
                writer.Write(this.timer);
                writer.Write(this.step);
            }

            public void LoadState(ref StateReader reader)
            {
                this.Volume = reader.ReadInt32();
                this.Duty = reader.ReadInt32();
                this.IsConstant = reader.ReadBool();
                this.Period = reader.ReadInt32();
                this.IsEnabled = reader.ReadBool();
                this.timer = reader.ReadInt32();
                this.step = reader.ReadInt32();
            }
        }
    }

    public sealed partial class VRCIRQ
    {
        public void SaveState(StateWriter writer)
        {
            writer.BeginSection("VRCIRQ");
            writer.Write(this.latch);
            writer.Write(this.counter);
            writer.Write(this.prescaler);
            writer.Write(this.isEnabled);
            writer.Write(this.isEnabledAfterAcknowledge);
            writer.Write(this.isCycleMode);
            writer.Write(this.IRQLine);
        }

        public void LoadState(ref StateReader reader)
        {
            reader.BeginSection("VRCIRQ");
            this.latch = reader.ReadInt32();
            this.counter = reader.ReadInt32();
            this.prescaler = reader.ReadInt32();
            this.isEnabled = reader.ReadBool();
            this.isEnabledAfterAcknowledge = reader.ReadBool();
            this.isCycleMode = reader.ReadBool();
            this.IRQLine = reader.ReadBool();
        }
    }
}
