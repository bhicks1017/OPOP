using System;
using System.Threading.Tasks;

namespace OPOP.Core.Interfaces
{
    /// <summary>
    /// Abstraction for NDI / network output. Implementations send RGBA frames to an NDI target.
    /// </summary>
    public interface INdiOutput : IDisposable
    {
        /// <summary>
        /// Start the NDI output device / sender.
        /// </summary>
        void Start(string name);

        /// <summary>
        /// Stop the NDI output device.
        /// </summary>
        void Stop();

        /// <summary>
        /// Send a single RGBA frame to the NDI output.
        /// Frame data expected to be width*height*4 bytes (RGBA32).
        /// </summary>
        void SendFrame(ReadOnlySpan<byte> rgba, int width, int height, long timestampMs = 0);
    }
}
