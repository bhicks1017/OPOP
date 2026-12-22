using System;

namespace OPOP.Core.Interfaces
{
    /// <summary>
    /// Optional interface for outputs that can accept PCM float audio frames.
    /// </summary>
    public interface IOutputAudio
    {
        /// <summary>
        /// Send interleaved PCM float samples in range [-1,1].
        /// </summary>
        /// <param name="samples">Interleaved audio samples.</param>
        /// <param name="channels">Channel count (e.g., 2 for stereo).</param>
        /// <param name="sampleRate">Sample rate in Hz (e.g., 48000).</param>
        void SendAudioFrame(ReadOnlyMemory<float> samples, int channels, int sampleRate);
    }
}
