namespace MICE.Nintendo.Mappers
{
    /// <summary>
    /// A sound chip on the cartridge (VRC6, Sunsoft 5B, Namco 163, MMC5). The Famicom mixes its output into the APU's
    /// through the cartridge connector's audio pins.
    /// </summary>
    public interface IExpansionAudio
    {
        /// <summary>
        /// Gets the chip's current output, on the same scale as the APU mix (one APU square at full volume is about 0.15).
        /// </summary>
        float Output { get; }
    }
}
