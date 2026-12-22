using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OPOP.Core.Audio.Aac;
using OPOP.Core.Services;

namespace OPOP.Core.Interfaces
{
    /// <summary>
    /// Minimal contract for OPOP Forge's unified A/V engine.
    /// It exposes the current managed demux/decode groundwork so higher layers can depend on
    /// a single engine abstraction without coupling to the eventual codec implementation.
    /// </summary>
    public interface IUnifiedAVDecoder : IDisposable
    {
        string EngineName { get; }

        Task<UnifiedAVDecoder.DecoderContext> OpenAsync(string filePath, CancellationToken cancellationToken = default);
        Task<UnifiedAVDecoder.AVSample> GetSampleAsync(uint trackIndex, uint sampleIndex, CancellationToken cancellationToken = default);
        Task<uint> FindSyncSampleAtTimeAsync(uint trackIndex, UInt64 timeMs, CancellationToken cancellationToken = default);
        Task<List<UnifiedAVDecoder.AVSample>> GetSyncronizedSampleRangeAsync(uint videoTrackIndex, uint audioTrackIndex, UInt64 startTimeMs, UInt64 endTimeMs, CancellationToken cancellationToken = default);
        Task<AacFrame?> DecodeAudioSampleAsync(uint trackIndex, uint sampleIndex, CancellationToken cancellationToken = default);
        bool TryDecodeAacSample(uint trackIndex, UnifiedAVDecoder.AVSample sample, out AacFrame? frame);
        void Close();
        string GetStatus();
    }
}