using System;

namespace OPOP.Core.Interfaces
{
    /// <summary>
    /// Represents an output destination for composited frames (file, screen, NDI, etc.).
    /// Minimal interface used by the NDI sender stub and other output adapters.
    /// </summary>
    public interface IOutput : IDisposable
    {
        /// <summary>
        /// Start the output with the given resolution and framerate.
        /// </summary>
        void Start(int width, int height, int fps);

        /// <summary>
        /// Stop the output.
        /// </summary>
        void Stop();

        /// <summary>
        /// Send a single composited frame in RGBA byte order. Frame buffer length is width*height*4.
        /// </summary>
        void SendFrame(ReadOnlyMemory<byte> rgbaFrame, int width, int height);

        /// <summary>
        /// Whether the output is currently running.
        /// </summary>
        bool IsRunning { get; }

        /// <summary>
        /// Human-friendly name for the output (e.g., "NDI: Playout Output").
        /// </summary>
        string Name { get; }
    }
}
