using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OPOP.Core.Audio.Aac;
using OPOP.Core.Interfaces;
using OPOP.Core.Services;

namespace OPOP.Server
{
    /// <summary>
    /// Small server-side adapter that owns OPOP Forge's unified decoder and presents the
    /// playback-specific surface used by PlaybackService.
    /// </summary>
    public sealed class ForgeAudioEngine : IDisposable
    {
        private readonly IUnifiedAVDecoder _decoder;

        public ForgeAudioEngine()
            : this(new UnifiedAVDecoder())
        {
        }

        public ForgeAudioEngine(IUnifiedAVDecoder decoder)
        {
            _decoder = decoder ?? throw new ArgumentNullException(nameof(decoder));
        }

        public string EngineName => _decoder.EngineName;

        public Task<UnifiedAVDecoder.DecoderContext> OpenAsync(string filePath, CancellationToken cancellationToken = default)
            => _decoder.OpenAsync(filePath, cancellationToken);

        public Task<UnifiedAVDecoder.AVSample> GetSampleAsync(uint trackIndex, uint sampleIndex, CancellationToken cancellationToken = default)
            => _decoder.GetSampleAsync(trackIndex, sampleIndex, cancellationToken);

        public Task<uint> FindSyncSampleAtTimeAsync(uint trackIndex, ulong timeMs, CancellationToken cancellationToken = default)
            => _decoder.FindSyncSampleAtTimeAsync(trackIndex, timeMs, cancellationToken);

        public Task<List<UnifiedAVDecoder.AVSample>> GetSyncronizedSampleRangeAsync(uint videoTrackIndex, uint audioTrackIndex, ulong startTimeMs, ulong endTimeMs, CancellationToken cancellationToken = default)
            => _decoder.GetSyncronizedSampleRangeAsync(videoTrackIndex, audioTrackIndex, startTimeMs, endTimeMs, cancellationToken);

        public Task<AacFrame?> DecodeAudioSampleAsync(uint trackIndex, uint sampleIndex, CancellationToken cancellationToken = default)
            => _decoder.DecodeAudioSampleAsync(trackIndex, sampleIndex, cancellationToken);

        public bool TryDecodeAacSample(uint trackIndex, UnifiedAVDecoder.AVSample sample, out AacFrame? frame)
            => _decoder.TryDecodeAacSample(trackIndex, sample, out frame);

        public void Close() => _decoder.Close();

        public string GetStatus() => _decoder.GetStatus();

        public void Dispose() => _decoder.Dispose();
    }
}