using System;
using System.Threading.Tasks;
using OPOP.Core.Models;

namespace OPOP.Server
{
    /// <summary>
    /// Shared playback state enum used by both the legacy MediaElement+ffmpeg
    /// engine (<see cref="PlaybackService"/>) and the unified LibVLC engine
    /// (<see cref="VlcPlaybackService"/>), so MainWindow can treat either engine
    /// uniformly via <see cref="IPlaybackEngine"/>.
    /// </summary>
    public enum PlaybackEngineState
    {
        Stopped,
        Playing,
        Paused
    }

    /// <summary>
    /// Common surface implemented by both playback engines so MainWindow can select
    /// between the legacy dual-clock engine and the unified LibVLC engine (controlled
    /// via SettingsService.UseLibVlcEngine) without large call-site rewrites.
    /// </summary>
    public interface IPlaybackEngine : IDisposable
    {
        PlaybackEngineState State { get; }
        bool PlaybackCompleted { get; }
        bool PlaybackFailed { get; }
        string? LastPlaybackErrorMessage { get; }
        Playlist? CurrentPlaylist { get; }
        int CurrentIndex { get; }

        event Action<PlaybackEngineState>? PlayStateChanged;
        event Action<float, float>? AudioLevelChanged;

        void SetClipAudioNormalizeEnabled(bool enabled);
        void SetPlaylist(Playlist pl);
        Task<bool> CueAsync(int index);
        Task<bool> AddClipAsync(string path);
        Task<bool> PlayAsync();
        Task<bool> PauseAsync();
        Task<bool> StopAsync();
        Task<bool> SeekAsync(double positionSeconds);

        void StartOutputs(int width = 1920, int height = 1080, int fps = 30);
        void StopOutputs();
        void RefreshAudioPathSilently();
        void AddOutput(OPOP.Core.Interfaces.IOutput output);
        void RemoveOutput(OPOP.Core.Interfaces.IOutput output);
        void EnqueueFrame(ReadOnlyMemory<byte> rgba, int width, int height);
        void EnqueueAudioFrame(ReadOnlyMemory<float> samples, int channels, int sampleRate);
        void EnqueueLiveAudio(ReadOnlyMemory<float> samples, int channels, int sampleRate);
    }
}
