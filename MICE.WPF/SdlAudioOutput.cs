using SDL;
using System;
using static SDL.SDL3;

namespace MICE.WPF
{
    /// <summary>
    /// Plays the emulator's samples through SDL3's audio (only SDL's audio subsystem is used; WPF owns the window).
    /// </summary>
    public sealed unsafe class SdlAudioOutput : IDisposable
    {
        private SDL_AudioStream* stream;

        private SdlAudioOutput(SDL_AudioStream* stream) => this.stream = stream;

        /// <summary>
        /// Opens the default playback device for mono float samples, or returns null if there's no sound.
        /// </summary>
        public static SdlAudioOutput? Open(int sampleRate)
        {
            if (!SDL_InitSubSystem(SDL_InitFlags.SDL_INIT_AUDIO))
            {
                return null;
            }

            var spec = new SDL_AudioSpec { format = SDL_AudioFormat.SDL_AUDIO_F32LE, channels = 1, freq = sampleRate };
            var stream = SDL_OpenAudioDeviceStream(SDL_AUDIO_DEVICE_DEFAULT_PLAYBACK, &spec, null, IntPtr.Zero);
            if (stream == null)
            {
                SDL_QuitSubSystem(SDL_InitFlags.SDL_INIT_AUDIO);
                return null;
            }

            SDL_ResumeAudioStreamDevice(stream);
            return new SdlAudioOutput(stream);
        }

        /// <summary>
        /// Gets the number of bytes queued and not played yet.
        /// </summary>
        public int QueuedBytes => this.stream == null ? 0 : SDL_GetAudioStreamQueued(this.stream);

        public void Push(ReadOnlySpan<float> samples)
        {
            fixed (float* data = samples)
            {
                SDL_PutAudioStreamData(this.stream, (IntPtr)data, samples.Length * sizeof(float));
            }
        }

        /// <summary>
        /// Drops whatever is queued (on pause or power off, so stale sound doesn't play later).
        /// </summary>
        public void Clear() => SDL_ClearAudioStream(this.stream);

        public void Dispose()
        {
            if (this.stream != null)
            {
                SDL_DestroyAudioStream(this.stream);
                this.stream = null;
                SDL_QuitSubSystem(SDL_InitFlags.SDL_INIT_AUDIO);
            }
        }
    }
}
