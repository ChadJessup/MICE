using MICE.Nintendo.Loaders;

namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/INES_Mapper_016
    // Bandai FCG-1/FCG-2 and LZ93D50 (Dragon Ball Z, SD Gundam, Famicom Jump II). The two chips have the same registers at
    // different addresses: FCG at $6000-$7FFF (submapper 4), LZ93D50 at $8000-$FFFF (submapper 5). Without a submapper
    // both ranges are decoded. Registers decode address & $0F:
    // - $0-$7: 1KB CHR banks. $8: 16KB PRG bank at $8000 ($C000 is fixed to the last bank).
    // - $9: mirroring (0 = vertical, 1 = horizontal, 2 = one-screen A, 3 = one-screen B).
    // - $A: bit 0 IRQ enable; acknowledges, and on the LZ93D50 copies the latch into the counter.
    // - $B/$C: IRQ value low/high. The FCG writes the counter itself, the LZ93D50 a latch; both are written here, which
    //   suits games for either chip.
    // - $D: serial EEPROM: bit 5 clock (SCL), bit 6 data (SDA), bit 7 read enable. Reading $6000-$7FFF gives SDA in bit 4.
    // The 16-bit counter counts down every CPU cycle while enabled, and raises an IRQ when it is 0 before the count
    // (which is what makes both Famicom Jump II and Magical Taruruuto-kun 2 work).
    // LZ93D50 boards with a battery have a 256-byte 24C02 EEPROM; it is kept in the start of the save RAM, so it is
    // saved like battery-backed PRG-RAM.
    [Mapper(MemoryMapperIds.Bandai)]
    public partial class BandaiFCG : BankedMapper
    {
        private readonly bool decodesLowRange;
        private readonly bool decodesHighRange;
        private readonly EEPROM24C02? eeprom;

        private bool isIRQEnabled;
        private int irqCounter;
        private int irqLatch;

        public BandaiFCG(NESCartridge cartridge, MemoryMapperIds id = MemoryMapperIds.Bandai)
            : base(cartridge, id)
        {
            this.decodesLowRange = cartridge.Submapper != 5;
            this.decodesHighRange = cartridge.Submapper != 4;
            this.hasProgramRAM = false;

            if (cartridge.HasBattery && cartridge.Submapper != 4)
            {
                this.eeprom = new EEPROM24C02(cartridge.SRAM);
            }

            this.SelectProgram16K(0, 0);
            this.SelectProgram16K(1, -1);
        }

        public override bool WatchesCPUCycles => true;

        public override void OnCPUCycle()
        {
            if (this.isIRQEnabled)
            {
                if (this.irqCounter == 0)
                {
                    this.IRQLine = true;
                }

                this.irqCounter = (this.irqCounter - 1) & 0xFFFF;
            }
        }

        protected override byte ReadLow(int address)
        {
            if (address >= 0x6000 && this.eeprom != null)
            {
                return (byte)((this.ReadOpenBus() & 0xEF) | (this.eeprom.Output ? 0x10 : 0x00));
            }

            return this.ReadOpenBus();
        }

        protected override void WriteLow(int address, byte value)
        {
            if (address >= 0x6000 && this.decodesLowRange)
            {
                this.WriteChipRegister(address & 0x0F, value);
            }
        }

        protected override void WriteRegister(int address, byte value)
        {
            if (this.decodesHighRange)
            {
                this.WriteChipRegister(address & 0x0F, value);
            }
        }

        private void WriteChipRegister(int register, byte value)
        {
            switch (register)
            {
                case <= 0x07:
                    this.SelectCharacter1K(register, value);
                    break;
                case 0x08:
                    this.SelectProgram16K(0, value & 0x0F);
                    break;
                case 0x09:
                    this.SetMirroring((value & 0x03) switch
                    {
                        0 => NametableMirroring.Vertical,
                        1 => NametableMirroring.Horizontal,
                        2 => NametableMirroring.ScreenA,
                        _ => NametableMirroring.ScreenB,
                    });
                    break;
                case 0x0A:
                    this.isIRQEnabled = (value & 0x01) != 0;
                    if (this.decodesHighRange)
                    {
                        this.irqCounter = this.irqLatch;
                    }

                    this.IRQLine = false;
                    break;
                case 0x0B:
                    this.irqLatch = (this.irqLatch & 0xFF00) | value;
                    this.irqCounter = (this.irqCounter & 0xFF00) | value;
                    break;
                case 0x0C:
                    this.irqLatch = (this.irqLatch & 0x00FF) | (value << 8);
                    this.irqCounter = (this.irqCounter & 0x00FF) | (value << 8);
                    break;
                case 0x0D:
                    this.eeprom?.Write(scl: (value & 0x20) != 0, sda: (value & 0x40) != 0);
                    break;
            }
        }
    }

    /// <summary>
    /// A 24C02: 256 bytes of serial EEPROM on an I2C bus (https://www.nesdev.org/wiki/24C02). The game drives the clock
    /// (SCL) and data (SDA) lines by writing a register; transfers are framed by START (SDA falls while SCL is high) and
    /// STOP (SDA rises while SCL is high), and every byte is followed by an acknowledge bit (0 = acknowledged).
    /// </summary>
    public sealed partial class EEPROM24C02
    {
        private enum State
        {
            Idle,
            DeviceAddress,
            WordAddress,
            Writing,
            Reading,
            SendingAck,
            WaitingForAck,
        }

        private readonly byte[] memory;
        private State state;
        private State stateAfterAck;
        private int bitCount;
        private int shiftRegister;
        private int address;
        private bool previousSCL;
        private bool previousSDA;

        /// <param name="memory">Where the 256 bytes are kept (the first 256 bytes of it are used).</param>
        public EEPROM24C02(byte[] memory) => this.memory = memory;

        /// <summary>
        /// Gets the level the EEPROM drives on SDA (true = high: released, or a 1 bit).
        /// </summary>
        public bool Output { get; private set; } = true;

        public void Write(bool scl, bool sda)
        {
            if (this.previousSCL && scl && this.previousSDA && !sda)
            {
                // START.
                this.state = State.DeviceAddress;
                this.bitCount = 0;
                this.shiftRegister = 0;
                this.Output = true;
            }
            else if (this.previousSCL && scl && !this.previousSDA && sda)
            {
                // STOP.
                this.state = State.Idle;
                this.Output = true;
            }
            else if (scl && !this.previousSCL)
            {
                this.OnClockRise(sda);
            }
            else if (!scl && this.previousSCL)
            {
                this.OnClockFall();
            }

            this.previousSCL = scl;
            this.previousSDA = sda;
        }

        private void OnClockRise(bool sda)
        {
            switch (this.state)
            {
                case State.DeviceAddress:
                case State.WordAddress:
                case State.Writing:
                    if (this.bitCount < 8)
                    {
                        this.shiftRegister = (this.shiftRegister << 1) | (sda ? 1 : 0);
                        this.bitCount++;
                    }

                    break;
                case State.Reading:
                    if (this.bitCount < 8)
                    {
                        this.Output = (this.shiftRegister & (0x80 >> this.bitCount)) != 0;
                        this.bitCount++;
                    }

                    break;
                case State.WaitingForAck:
                    // The game acknowledges (SDA low) to read on; otherwise the read ends.
                    this.stateAfterAck = sda ? State.Idle : State.Reading;
                    this.shiftRegister = this.memory[this.address];
                    break;
            }
        }

        private void OnClockFall()
        {
            switch (this.state)
            {
                case State.DeviceAddress:
                    if (this.bitCount == 8)
                    {
                        if ((this.shiftRegister & 0xF0) == 0xA0)
                        {
                            var isRead = (this.shiftRegister & 0x01) != 0;
                            this.stateAfterAck = isRead ? State.Reading : State.WordAddress;
                            this.shiftRegister = isRead ? this.memory[this.address] : 0;
                            this.Acknowledge();
                        }
                        else
                        {
                            this.state = State.Idle;
                        }
                    }

                    break;
                case State.WordAddress:
                    if (this.bitCount == 8)
                    {
                        this.address = this.shiftRegister & 0xFF;
                        this.stateAfterAck = State.Writing;
                        this.Acknowledge();
                    }

                    break;
                case State.Writing:
                    if (this.bitCount == 8)
                    {
                        this.memory[this.address] = (byte)this.shiftRegister;
                        this.address = (this.address + 1) & 0xFF;
                        this.stateAfterAck = State.Writing;
                        this.Acknowledge();
                    }

                    break;
                case State.Reading:
                    if (this.bitCount == 8)
                    {
                        this.address = (this.address + 1) & 0xFF;
                        this.state = State.WaitingForAck;
                        this.Output = true;
                    }

                    break;
                case State.SendingAck:
                case State.WaitingForAck:
                    this.state = this.stateAfterAck;
                    this.bitCount = 0;
                    if (this.state != State.Reading)
                    {
                        this.shiftRegister = 0;
                    }

                    this.Output = true;
                    break;
            }
        }

        /// <summary>
        /// Pulls SDA low for the acknowledge bit that follows a received byte.
        /// </summary>
        private void Acknowledge()
        {
            this.state = State.SendingAck;
            this.bitCount = 0;
            this.Output = false;
        }
    }
}
