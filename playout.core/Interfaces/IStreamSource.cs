using System;
using System.Threading.Tasks;

namespace OPOP.Core.Interfaces
{
    /// <summary>
    /// Represents a live or file-based stream source (NDI, RTSP, file, capture card).
    /// Implementations should expose start/stop and provide frames or a playback handle.
    /// </summary>
    public interface IStreamSource : IDisposable
    {
        string Id { get; }
        string? Name { get; }

        /// <summary>
        /// Start the source and prepare frames for reading.
        /// </summary>
        Task StartAsync();

        /// <summary>
        /// Stop the source and release resources.
        /// </summary>
        Task StopAsync();

        /// <summary>
        /// Indicates whether the source is currently running.
        /// </summary>
        bool IsRunning { get; }
    }
}
