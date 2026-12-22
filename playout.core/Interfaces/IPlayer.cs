using System;
using System.Threading.Tasks;

namespace OPOP.Core.Interfaces
{
    /// <summary>
    /// High-level player abstraction used by the scheduler/playout engine.
    /// </summary>
    public interface IPlayer : IDisposable
    {
        /// <summary>
        /// Play a file or stream source. If sourceId corresponds to an IStreamSource the player should attach to it.
        /// </summary>
        Task PlayAsync(string sourceId);

        /// <summary>
        /// Cue a source at an optional start position (seconds) but do not start playback.
        /// </summary>
        Task CueAsync(string sourceId, double? startSeconds = null);

        /// <summary>
        /// Cue prepares the source to play at a given position (seconds) without starting playback.
        ///
        /// Note: single nullable overload is sufficient; removed duplicate non-nullable overload to
        /// avoid implementation ambiguity for consumers.
        /// </summary>

        Task StopAsync();

        /// <summary>
        /// Pause the current playback (if supported)
        /// </summary>
        Task PauseAsync();

        bool IsPlaying { get; }
    }
}
