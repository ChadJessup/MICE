using MICE.Common.Interfaces;
using MICE.CPU.MOS6502;
using MICE.Nintendo.Handlers;
using MICE.Nintendo.Loaders;
using MICE.PPU.RicohRP2C02;
using MICE.PPU.RicohRP2C02.Handlers;

namespace MICE.Nintendo
{
    public class NESContext
    {
        // Logging is set up by the front end (the core only writes to Serilog's static Log, a no-op until configured).
        public NESContext(
            ICPU cpu,
            RicohRP2C02 ppu,
            PixelMuxer pixelMuxer,
            InputHandler inputHandler,
            ScrollHandler scrollHandler,
            PaletteHandler paletteHandler,
            BackgroundHandler backgroundHandler,
            MICE.Nintendo.Components.APU apu)
        {
            this.APU = apu;
            this.CPU = cpu;
            this.PPU = ppu;
            this.PixelMuxer = pixelMuxer;
            this.InputHandler = inputHandler;
            this.ScrollHandler = scrollHandler;
            this.PaletteHandler = paletteHandler;
            this.BackgroundHandler = backgroundHandler;
        }

        public ICPU CPU { get; }
        public MICE.Nintendo.Components.APU APU { get; }
        public RicohRP2C02 PPU { get; }
        public PixelMuxer PixelMuxer { get; }
        public InputHandler InputHandler { get; }
        public ScrollHandler ScrollHandler { get; }
        public PaletteHandler PaletteHandler { get; }
        public BackgroundHandler BackgroundHandler { get; }
    }
}
