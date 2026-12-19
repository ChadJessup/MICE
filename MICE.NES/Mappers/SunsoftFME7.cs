using MICE.Nintendo.Loaders;
using System;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/Sunsoft_FME-7
    // Sunsoft FME-7 and 5A/5B (Batman: Return of the Joker, Gimmick!, Hebereke). $8000-$9FFF selects a command, and
    // $A000-$BFFF writes its parameter:
    // - $0-$7: 1KB CHR banks.
    // - $8: the $6000-$7FFF window: bits 0-5 bank, bit 6 RAM (1) or ROM (0), bit 7 RAM enable (open bus when clear).
    // - $9, $A, $B: 8KB PRG banks at $8000, $A000, $C000. $E000 is fixed to the last bank.
    // - $C: mirroring (0 = vertical, 1 = horizontal, 2 = one-screen A, 3 = one-screen B).
    // - $D: IRQ control: bit 0 IRQ enable, bit 7 counter enable; acknowledges.
    // - $E/$F: IRQ counter low/high.
    // The 16-bit counter counts down every CPU cycle while enabled; going from $0000 to $FFFF raises an IRQ if enabled.
    // The 5B adds a YM2149-style sound chip: $C000-$DFFF selects its register, $E000-$FFFF writes it (see Sunsoft5BAudio).
    [Mapper(MemoryMapperIds.SunSoft5FME7)]
    public partial class SunsoftFME7 : BankedMapper
    {
        private readonly Sunsoft5BAudio audio = new Sunsoft5BAudio();

        private int command;
        private bool isIRQEnabled;
        private bool isCounterEnabled;
        private int irqCounter;

        public SunsoftFME7(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.SunSoft5FME7)
            : base(cartridge, id)
        {
            this.SelectProgramROMAt6000(0);
            this.SelectProgram8K(3, -1);
        }

        public override bool WatchesCPUCycles => true;

        public override IExpansionAudio? ExpansionAudio => this.audio;

        public override void OnCPUCycle()
        {
            if (this.isCounterEnabled)
            {
                this.irqCounter = (this.irqCounter - 1) & 0xFFFF;
                if (this.irqCounter == 0xFFFF && this.isIRQEnabled)
                {
                    this.IRQLine = true;
                }
            }

            this.audio.Clock();
        }

        protected override void WriteRegister(int address, byte value)
        {
            switch (address & 0xE000)
            {
                case 0x8000:
                    this.command = value & 0x0F;
                    break;
                case 0xA000:
                    this.WriteCommand(value);
                    break;
                case 0xC000:
                    this.audio.SelectRegister(value);
                    break;
                default:
                    this.audio.Write(value);
                    break;
            }
        }

        private void WriteCommand(byte value)
        {
            switch (this.command)
            {
                case <= 0x07:
                    this.SelectCharacter1K(this.command, value);
                    break;
                case 0x08:
                    if ((value & 0x40) != 0)
                    {
                        this.SelectProgramRAMAt6000(value & 0x3F);
                        this.isProgramRAMEnabled = (value & 0x80) != 0;
                    }
                    else
                    {
                        this.SelectProgramROMAt6000(value & 0x3F);
                    }

                    break;
                case 0x09:
                case 0x0A:
                case 0x0B:
                    this.SelectProgram8K(this.command - 0x09, value & 0x3F);
                    break;
                case 0x0C:
                    this.SetMirroring((value & 0x03) switch
                    {
                        0 => NametableMirroring.Vertical,
                        1 => NametableMirroring.Horizontal,
                        2 => NametableMirroring.ScreenA,
                        _ => NametableMirroring.ScreenB,
                    });
                    break;
                case 0x0D:
                    this.isIRQEnabled = (value & 0x01) != 0;
                    this.isCounterEnabled = (value & 0x80) != 0;
                    this.IRQLine = false;
                    break;
                case 0x0E:
                    this.irqCounter = (this.irqCounter & 0xFF00) | value;
                    break;
                case 0x0F:
                    this.irqCounter = (this.irqCounter & 0x00FF) | (value << 8);
                    break;
            }
        }
    }

    /// <summary>
    /// The Sunsoft 5B's sound (https://www.nesdev.org/wiki/Sunsoft_5B_audio): a YM2149F with three square-wave channels,
    /// a noise generator and an envelope generator. Registers:
    /// - $0-$5: channel A, B, C periods (12 bits, low byte then high nibble). A channel toggles every 16 * period CPU
    ///   cycles, so its frequency is CPU / (32 * period).
    /// - $6: noise period (5 bits). $7: bits 0-2 disable the tones of A, B, C; bits 3-5 disable their noise.
    /// - $8-$A: channel volumes (bits 0-3), bit 4 uses the envelope instead.
    /// - $B/$C: envelope period (16 bits). $D: envelope shape (continue, attack, alternate, hold); writing restarts it.
    /// Volumes are logarithmic: 3dB for each step of the 4-bit volume (1.5dB per step of the 5-bit envelope).
    /// </summary>
    public sealed partial class Sunsoft5BAudio : IExpansionAudio
    {
        /// <summary>
        /// One channel at full volume relative to the APU mix (about as loud as a full-volume APU square).
        /// </summary>
        private const float ChannelScale = 0.15f;

        // Output levels for the 32 envelope steps; a 4-bit volume v uses step 2v + 1.
        private static readonly float[] Levels = BuildLevels();

        private static float[] BuildLevels()
        {
            var levels = new float[32];
            for (int i = 1; i < 32; i++)
            {
                levels[i] = ChannelScale * (float)Math.Pow(10, (i - 31) * 1.5 / 20.0);
            }

            return levels;
        }

        private readonly byte[] registers = new byte[16];
        private int selectedRegister;

        private readonly int[] toneTimers = new int[3];
        private readonly bool[] toneOutputs = new bool[3];

        private int noiseTimer;
        private int noiseShift = 1;

        private int envelopeTimer;
        private int envelopeStep;
        private bool isEnvelopeHeld;
        private bool isEnvelopeDescending;

        // The YM2149 runs on CPU / 16 here (the 5B divides M2 internally).
        private int prescaler;

        public float Output
        {
            get
            {
                var mixer = this.registers[7];
                var isNoiseHigh = (this.noiseShift & 1) != 0;
                float sum = 0;

                for (int channel = 0; channel < 3; channel++)
                {
                    var tonePasses = this.toneOutputs[channel] || (mixer & (1 << channel)) != 0;
                    var noisePasses = isNoiseHigh || (mixer & (8 << channel)) != 0;
                    if (!tonePasses || !noisePasses)
                    {
                        continue;
                    }

                    var volume = this.registers[8 + channel];
                    var level = (volume & 0x10) != 0 ? this.EnvelopeLevel : ((volume & 0x0F) == 0 ? 0 : ((volume & 0x0F) * 2) + 1);
                    sum += Levels[level];
                }

                return sum;
            }
        }

        private int EnvelopeLevel => this.isEnvelopeDescending ? 31 - this.envelopeStep : this.envelopeStep;

        public void SelectRegister(byte value) => this.selectedRegister = value & 0x0F;

        public void Write(byte value)
        {
            this.registers[this.selectedRegister] = value;

            if (this.selectedRegister == 0x0D)
            {
                // Restart the envelope with the new shape: attack (bit 2) starts rising, otherwise falling.
                this.envelopeStep = 0;
                this.isEnvelopeHeld = false;
                this.isEnvelopeDescending = (value & 0x04) == 0;
                this.envelopeTimer = 0;
            }
        }

        public void Clock()
        {
            if (++this.prescaler < 16)
            {
                return;
            }

            this.prescaler = 0;

            for (int channel = 0; channel < 3; channel++)
            {
                var period = Math.Max(1, this.registers[channel * 2] | ((this.registers[(channel * 2) + 1] & 0x0F) << 8));
                if (++this.toneTimers[channel] >= period)
                {
                    this.toneTimers[channel] = 0;
                    this.toneOutputs[channel] = !this.toneOutputs[channel];
                }
            }

            // Noise is clocked at half the tone rate: a 17-bit LFSR with taps at bits 0 and 3.
            var noisePeriod = Math.Max(1, this.registers[6] & 0x1F);
            if (++this.noiseTimer >= noisePeriod * 2)
            {
                this.noiseTimer = 0;
                var feedback = (this.noiseShift ^ (this.noiseShift >> 3)) & 1;
                this.noiseShift = (this.noiseShift >> 1) | (feedback << 16);
            }

            var envelopePeriod = Math.Max(1, this.registers[0x0B] | (this.registers[0x0C] << 8));
            if (++this.envelopeTimer >= envelopePeriod)
            {
                this.envelopeTimer = 0;
                this.StepEnvelope();
            }
        }

        private void StepEnvelope()
        {
            if (this.isEnvelopeHeld)
            {
                return;
            }

            if (++this.envelopeStep < 32)
            {
                return;
            }

            // End of a 32-step ramp: what happens next depends on the shape.
            var shape = this.registers[0x0D];
            var isContinue = (shape & 0x08) != 0;
            var isAlternate = (shape & 0x02) != 0;
            var isHold = (shape & 0x01) != 0;

            if (!isContinue)
            {
                // Shapes 0-7 end at 0.
                this.envelopeStep = 31;
                this.isEnvelopeDescending = true;
                this.isEnvelopeHeld = true;
                return;
            }

            if (isHold)
            {
                this.envelopeStep = 31;
                if (isAlternate)
                {
                    this.isEnvelopeDescending = !this.isEnvelopeDescending;
                }

                this.isEnvelopeHeld = true;
                return;
            }

            this.envelopeStep = 0;
            if (isAlternate)
            {
                this.isEnvelopeDescending = !this.isEnvelopeDescending;
            }
        }
    }
}
