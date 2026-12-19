namespace MICE.Nintendo.Mappers
{
    // https://www.nesdev.org/wiki/VRC_IRQ
    // The IRQ counter Konami put in the VRC4, VRC6 and VRC7. An 8-bit counter counts up from a latch and raises an IRQ
    // when it overflows (and reloads from the latch). It is clocked either every CPU cycle (cycle mode) or about once a
    // scanline (scanline mode): a prescaler counts 341 down by 3 each CPU cycle, which works out to 113.667 cycles.
    public sealed partial class VRCIRQ
    {
        private int latch;
        private int counter;
        private int prescaler;
        private bool isEnabled;
        private bool isEnabledAfterAcknowledge;
        private bool isCycleMode;

        /// <summary>
        /// Gets whether the IRQ is raised.
        /// </summary>
        public bool IRQLine { get; private set; }

        public void WriteLatch(int value) => this.latch = value & 0xFF;

        public void WriteLatchLow(int value) => this.latch = (this.latch & 0xF0) | (value & 0x0F);

        public void WriteLatchHigh(int value) => this.latch = (this.latch & 0x0F) | ((value & 0x0F) << 4);

        /// <summary>
        /// The control register: bit 0 enables the IRQ again after an acknowledge, bit 1 enables it now, bit 2 picks cycle
        /// mode. Writing it acknowledges the IRQ and, if enabled, reloads the counter and resets the prescaler.
        /// </summary>
        public void WriteControl(int value)
        {
            this.isEnabledAfterAcknowledge = (value & 0x01) != 0;
            this.isEnabled = (value & 0x02) != 0;
            this.isCycleMode = (value & 0x04) != 0;

            if (this.isEnabled)
            {
                this.counter = this.latch;
                this.prescaler = 341;
            }

            this.IRQLine = false;
        }

        public void Acknowledge()
        {
            this.IRQLine = false;
            this.isEnabled = this.isEnabledAfterAcknowledge;
        }

        /// <summary>
        /// Called every CPU cycle.
        /// </summary>
        public void Clock()
        {
            if (!this.isEnabled)
            {
                return;
            }

            if (this.isCycleMode)
            {
                this.ClockCounter();
                return;
            }

            this.prescaler -= 3;
            if (this.prescaler <= 0)
            {
                this.prescaler += 341;
                this.ClockCounter();
            }
        }

        private void ClockCounter()
        {
            if (this.counter == 0xFF)
            {
                this.counter = this.latch;
                this.IRQLine = true;
            }
            else
            {
                this.counter++;
            }
        }
    }
}
