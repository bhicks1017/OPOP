using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OPOP.Core.Audio.Aac;
using OPOP.Core.Parsing;

namespace OPOP.Core.Services;

/// <summary>
/// Unified A/V decoder that extracts synchronized audio and video samples from a single demux point.
/// Primary pathway: in-house managed MP4/MOV box parser (<see cref="Mp4BoxParser"/>) - no native
/// isobmff.dll dependency, safe to distribute. Fallback: FFmpeg-based metadata/decode for containers
/// the managed parser cannot handle (MKV, MPEG, AVI, or malformed MP4/MOV files).
///
/// This service supports eliminating the "two independent clocks" architecture issue by ensuring
/// audio and video samples are sourced from the same container timeline, reducing drift and
/// lip-sync issues.
/// </summary>
public class UnifiedAVDecoder : OPOP.Core.Interfaces.IUnifiedAVDecoder, IDisposable
{
    /// <summary>
    /// Product name for OPOP's in-house unified demux/decode engine.
    /// Full name: OPOP Forge.
    /// This managed MP4/MOV parsing + native AAC-LC decode groundwork is surfaced in diagnostics/logs
    /// so native vs. ffmpeg-fallback playback is identifiable at a glance.
    /// </summary>
    public const string EngineDisplayName = "OPOP Forge";

    public string EngineName => EngineDisplayName;

    private readonly ContainerAnalyzer _analyzer;
    private Mp4ContainerInfo? _currentContainer;
    private string? _currentFilePath;
    private bool _isOpen;
    private readonly object _lockObj = new object();

    // Lazily-created AAC-LC decoders, keyed by track index. One stateful decoder per audio
    // track is required because overlap-add state (OverlapAddState) must persist across
    // consecutive frames within the same track/stream.
    private readonly Dictionary<uint, AacLcDecoder?> _aacDecoders = new();

    public class AVSample
    {
        public uint TrackIndex { get; set; }
        public uint SampleIndex { get; set; }
        public byte[] Data { get; set; } = Array.Empty<byte>();
        public UInt64 PresentationTimeMs { get; set; }
        public UInt64 DurationMs { get; set; }
        public bool IsSyncSample { get; set; }  // Keyframe indicator
        public string TrackType { get; set; } = string.Empty;  // "video" or "audio"
        public string CodecName { get; set; } = string.Empty;
    }

    public class DecoderContext
    {
        public string FilePath { get; set; } = string.Empty;
        public ContainerAnalyzer.ContainerMetadata? Metadata { get; set; }
        public List<TrackContext> Tracks { get; set; } = new();
        public bool UsesManagedParser { get; set; }
        public string? ErrorMessage { get; set; }
    }

    public class TrackContext
    {
        public uint TrackIndex { get; set; }
        public string TrackType { get; set; } = string.Empty;  // "video" or "audio"
        public string CodecName { get; set; } = string.Empty;
        public uint SampleCount { get; set; }
        public uint TimeScale { get; set; }
        public UInt64 DurationTicks { get; set; }  // In track timescale
        public uint Width { get; set; }  // Video only
        public uint Height { get; set; }  // Video only
        public uint SampleRate { get; set; }  // Audio only
        public uint Channels { get; set; }  // Audio only
        public byte[]? DecoderConfigData { get; set; }  // For passing to codec/decoder
    }

    public UnifiedAVDecoder(string ndiResolution = "1280x720")
    {
        _analyzer = new ContainerAnalyzer(ndiResolution);
        _isOpen = false;
    }

    /// <summary>
    /// Open a file for unified A/V decoding.
    /// </summary>
    public async Task<DecoderContext> OpenAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
        {
            return new DecoderContext
            {
                FilePath = filePath,
                ErrorMessage = "File not found"
            };
        }

        lock (_lockObj)
        {
            if (_isOpen)
                CloseInternal();
        }

        try
        {
            var context = new DecoderContext { FilePath = filePath };

            // Analyze container (format detection + metadata hints for fallback cases).
            var metadata = await _analyzer.AnalyzeAsync(filePath).ConfigureAwait(false);
            context.Metadata = metadata;

            // Only MP4/MOV containers are handled by the in-house managed parser; everything
            // else (MKV, MPEG, AVI) falls back to ffmpeg-based metadata/decode.
            var isMp4Family = metadata.Format == ContainerAnalyzer.ContainerFormat.MP4
                || metadata.Format == ContainerAnalyzer.ContainerFormat.MOV;

            if (isMp4Family)
            {
                var parsed = await Task.Run(() => new Mp4BoxParser().Parse(filePath), cancellationToken).ConfigureAwait(false);

                if (parsed.IsValid)
                {
                    context.UsesManagedParser = true;
                    context.Tracks = BuildTrackContextsFromMp4Container(parsed);

                    lock (_lockObj)
                    {
                        _currentContainer = parsed;
                        _currentFilePath = filePath;
                        _isOpen = true;
                    }

                    System.Diagnostics.Debug.WriteLine(
                        $"{EngineDisplayName} opened {filePath}: managedParser=true, " +
                        $"tracks={context.Tracks.Count}, duration={parsed.DurationSeconds * 1000:F0}ms");

                    return context;
                }

                // Managed parser failed (corrupt/unsupported variant) - fall back below.
                context.ErrorMessage = $"Managed MP4/MOV parse failed: {parsed.ErrorMessage}";
            }
            else
            {
                context.ErrorMessage = $"Container format {metadata.Format} is not handled by the managed parser; using ffmpeg fallback.";
            }

            // FFmpeg fallback: populate basic context from analyzer metadata hints.
            context.UsesManagedParser = false;
            context.Tracks = BuildTrackContextsFromFFmpegMetadata(metadata);

            return context;
        }
        catch (Exception ex)
        {
            return new DecoderContext
            {
                FilePath = filePath,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    /// Build track contexts directly from the managed parser's container info.
    /// </summary>
    private static List<TrackContext> BuildTrackContextsFromMp4Container(Mp4ContainerInfo container)
    {
        var tracks = new List<TrackContext>();

        for (var i = 0; i < container.Tracks.Count; i++)
        {
            var track = container.Tracks[i];
            if (track.TrackType != Mp4TrackType.Video && track.TrackType != Mp4TrackType.Audio)
                continue;

            tracks.Add(new TrackContext
            {
                TrackIndex = (uint)i,
                TrackType = track.TrackType == Mp4TrackType.Video ? "video" : "audio",
                CodecName = track.CodecFourCc,
                SampleCount = (uint)track.Samples.Count,
                TimeScale = track.TimeScale,
                DurationTicks = (UInt64)Math.Max(0, track.DurationTicks),
                Width = track.Width,
                Height = track.Height,
                SampleRate = track.SampleRate,
                Channels = track.Channels,
                DecoderConfigData = track.DecoderConfigData
            });
        }

        return tracks;
    }

    /// <summary>
    /// Build track contexts from FFmpeg/analyzer metadata (fallback path for non-MP4-family
    /// containers or when the managed parser cannot parse a given file).
    /// </summary>
    private static List<TrackContext> BuildTrackContextsFromFFmpegMetadata(
        ContainerAnalyzer.ContainerMetadata metadata)
    {
        var tracks = new List<TrackContext>();

        if (metadata.VideoTrackCount > 0)
        {
            tracks.Add(new TrackContext
            {
                TrackIndex = 0,
                TrackType = "video",
                CodecName = metadata.VideoCodec ?? "unknown",
                Width = metadata.Width,
                Height = metadata.Height,
                TimeScale = 30000,  // Default; refined by ffprobe when fallback decode is implemented
            });
        }

        if (metadata.AudioTrackCount > 0)
        {
            tracks.Add(new TrackContext
            {
                TrackIndex = metadata.VideoTrackCount,
                TrackType = "audio",
                CodecName = metadata.AudioCodec ?? "unknown",
                SampleRate = metadata.SampleRate,
                Channels = metadata.Channels,
                TimeScale = metadata.SampleRate > 0 ? metadata.SampleRate : 48000,
            });
        }

        return tracks;
    }

    /// <summary>
    /// Get a specific sample (frame/audio chunk) from a track.
    /// </summary>
    public Task<AVSample> GetSampleAsync(uint trackIndex, uint sampleIndex,
        CancellationToken cancellationToken = default)
    {
        if (!_isOpen || _currentContainer == null || _currentFilePath == null)
        {
            return Task.FromResult(new AVSample { Data = Array.Empty<byte>() });
        }

        return Task.Run(() =>
        {
            try
            {
                Mp4TrackInfo track;
                string filePath;
                lock (_lockObj)
                {
                    if (!_isOpen || _currentContainer == null || _currentFilePath == null)
                        return new AVSample { Data = Array.Empty<byte>() };

                    if (trackIndex >= _currentContainer.Tracks.Count)
                        return new AVSample { Data = Array.Empty<byte>() };

                    track = _currentContainer.Tracks[(int)trackIndex];
                    filePath = _currentFilePath;
                }

                if (sampleIndex >= track.Samples.Count)
                    return new AVSample { Data = Array.Empty<byte>() };

                var sampleEntry = track.Samples[(int)sampleIndex];
                var data = Mp4BoxParser.ReadSampleData(filePath, sampleEntry);

                return new AVSample
                {
                    TrackIndex = trackIndex,
                    SampleIndex = sampleIndex,
                    Data = data,
                    PresentationTimeMs = TicksToMs((ulong)Math.Max(0, sampleEntry.PresentationTime), track.TimeScale),
                    DurationMs = TicksToMs(sampleEntry.Duration, track.TimeScale),
                    IsSyncSample = sampleEntry.IsSyncSample,
                    TrackType = track.TrackType == Mp4TrackType.Video ? "video" : "audio",
                    CodecName = track.CodecFourCc
                };
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Sample extraction error: {ex.Message}");
                return new AVSample { Data = Array.Empty<byte>() };
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Find the nearest sync sample (keyframe) at or before a given timestamp.
    /// Used for seeking without full decode.
    /// </summary>
    public Task<uint> FindSyncSampleAtTimeAsync(uint trackIndex, UInt64 timeMs,
        CancellationToken cancellationToken = default)
    {
        if (!_isOpen || _currentContainer == null)
            return Task.FromResult(0u);

        return Task.Run(() =>
        {
            try
            {
                lock (_lockObj)
                {
                    if (!_isOpen || _currentContainer == null || trackIndex >= _currentContainer.Tracks.Count)
                        return 0u;

                    var track = _currentContainer.Tracks[(int)trackIndex];
                    var sampleIndex = FindSampleAtTime(track, timeMs);
                    return FindPrecedingSyncSample(track, sampleIndex);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Sync sample search error: {ex.Message}");
                return 0u;
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Extract a range of samples for synchronized A/V decoding.
    /// Ensures that video and audio samples are aligned to the same presentation time.
    /// </summary>
    public Task<List<AVSample>> GetSyncronizedSampleRangeAsync(
        uint videoTrackIndex, uint audioTrackIndex, UInt64 startTimeMs, UInt64 endTimeMs,
        CancellationToken cancellationToken = default)
    {
        var samples = new List<AVSample>();

        if (!_isOpen || _currentContainer == null)
            return Task.FromResult(samples);

        return Task.Run(() =>
        {
            try
            {
                lock (_lockObj)
                {
                    if (!_isOpen || _currentContainer == null)
                        return samples;

                    if (videoTrackIndex < _currentContainer.Tracks.Count)
                    {
                        AppendSamplesInRange(_currentContainer.Tracks[(int)videoTrackIndex],
                            videoTrackIndex, "video", startTimeMs, endTimeMs, samples);
                    }

                    if (audioTrackIndex < _currentContainer.Tracks.Count)
                    {
                        AppendSamplesInRange(_currentContainer.Tracks[(int)audioTrackIndex],
                            audioTrackIndex, "audio", startTimeMs, endTimeMs, samples);
                    }

                    // Sort by presentation time to maintain sync
                    return samples.OrderBy(s => s.PresentationTimeMs).ToList();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Sample range extraction error: {ex.Message}");
                return samples;
            }
        }, cancellationToken);
    }

    private static void AppendSamplesInRange(Mp4TrackInfo track, uint trackIndex, string trackType,
        UInt64 startTimeMs, UInt64 endTimeMs, List<AVSample> samples)
    {
        var startIndex = FindSampleAtTime(track, startTimeMs);
        var endIndex = FindSampleAtTime(track, endTimeMs);

        for (var i = startIndex; i <= endIndex && i < track.Samples.Count; i++)
        {
            var entry = track.Samples[(int)i];
            samples.Add(new AVSample
            {
                TrackIndex = trackIndex,
                SampleIndex = i,
                TrackType = trackType,
                PresentationTimeMs = TicksToMs((ulong)Math.Max(0, entry.PresentationTime), track.TimeScale),
                DurationMs = TicksToMs(entry.Duration, track.TimeScale),
                IsSyncSample = entry.IsSyncSample
            });
        }
    }

    /// <summary>
    /// Finds the sample index whose presentation time is at or just before the given timestamp,
    /// using a linear scan of the flattened sample table (samples are in presentation order).
    /// </summary>
    private static uint FindSampleAtTime(Mp4TrackInfo track, UInt64 timeMs)
    {
        if (track.Samples.Count == 0)
            return 0;

        var targetTicks = MsToTicks(timeMs, track.TimeScale);

        uint best = 0;
        for (var i = 0; i < track.Samples.Count; i++)
        {
            if (track.Samples[i].PresentationTime <= targetTicks)
            {
                best = (uint)i;
            }
            else
            {
                break;
            }
        }

        return best;
    }

    private static uint FindPrecedingSyncSample(Mp4TrackInfo track, uint sampleIndex)
    {
        if (track.Samples.Count == 0)
            return 0;

        var clamped = Math.Min(sampleIndex, (uint)track.Samples.Count - 1);
        for (var i = (int)clamped; i >= 0; i--)
        {
            if (track.Samples[i].IsSyncSample)
                return (uint)i;
        }

        return 0;
    }

    private static UInt64 TicksToMs(UInt64 ticks, uint timeScale)
    {
        if (timeScale == 0)
            return 0;

        return (UInt64)((double)ticks * 1000.0 / timeScale);
    }

    private static long MsToTicks(UInt64 timeMs, uint timeScale)
    {
        if (timeScale == 0)
            return 0;

        return (long)((double)timeMs * timeScale / 1000.0);
    }

    /// <summary>
    /// Close the current file and free resources.
    /// </summary>
    public void Close()
    {
        lock (_lockObj)
        {
            CloseInternal();
        }
    }

    private void CloseInternal()
    {
        _currentContainer = null;
        _currentFilePath = null;
        _isOpen = false;
        _aacDecoders.Clear();
    }

    /// <summary>
    /// Decodes a raw AAC access unit sample (as returned by <see cref="GetSampleAsync"/>) into a
    /// frame of PCM audio, using the per-track AAC-LC decoder (created lazily from the track's
    /// AudioSpecificConfig). Returns null (never throws) if the track is not AAC, the config is
    /// missing/unsupported (e.g. HE-AAC/SBR, multichannel), or decode fails for this access unit -
    /// callers should treat a null result as "fall back to ffmpeg" for that track.
    /// </summary>
    public Task<AacFrame?> DecodeAudioSampleAsync(uint trackIndex, uint sampleIndex,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(async () =>
        {
            var sample = await GetSampleAsync(trackIndex, sampleIndex, cancellationToken).ConfigureAwait(false);
            TryDecodeAacSample(trackIndex, sample, out var frame);
            return frame;
        }, cancellationToken);
    }

    /// <summary>
    /// Decodes an already-fetched <see cref="AVSample"/> (from <see cref="GetSampleAsync"/>) using
    /// the cached per-track AAC-LC decoder, without re-reading the sample from disk. This is the
    /// building block for continuous streaming decode (feeding consecutive samples through the
    /// same stateful decoder for correct overlap-add reconstruction). Returns false (frame null)
    /// for non-AAC tracks, unsupported configs, or any per-frame decode error - callers should
    /// treat false as a signal to fall back to ffmpeg for this track/stream.
    /// </summary>
    public bool TryDecodeAacSample(uint trackIndex, AVSample sample, out AacFrame? frame)
    {
        frame = null;

        if (sample.Data.Length == 0 || sample.TrackType != "audio")
            return false;

        AacLcDecoder? decoder;
        lock (_lockObj)
        {
            decoder = GetOrCreateAacDecoderLocked(trackIndex);
        }

        if (decoder == null)
            return false;

        try
        {
            frame = decoder.DecodeFrame(sample.Data);

            if (frame?.PredictorDataPresentIgnored == true &&
                _predictorIgnoredLoggedTracks.Add(trackIndex))
            {
                // Log once per track (not per-frame) so a stream that sets predictor_data_present
                // throughout doesn't spam the log, while still making it visible in diagnostics
                // that this file is relying on the "skip but don't apply" prediction fallback.
                System.Diagnostics.Debug.WriteLine(
                    $"AAC track {trackIndex}: predictor_data_present set but ignored (no Main-profile " +
                    "predictor applied); decode continues natively without ffmpeg handoff.");
            }

            if (frame?.TnsDataPresentIgnored == true &&
                _tnsIgnoredLoggedTracks.Add(trackIndex))
            {
                // Same one-time-per-track diagnostic pattern as predictor_data_present above.
                System.Diagnostics.Debug.WriteLine(
                    $"AAC track {trackIndex}: tns_data_present set but ignored (TNS noise-shaping " +
                    "filter not applied); decode continues natively without ffmpeg handoff.");
            }

            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"AAC decode failed for track {trackIndex} sample {sample.SampleIndex}: {ex.Message}");
            return false;
        }
    }

    private readonly System.Collections.Generic.HashSet<uint> _predictorIgnoredLoggedTracks = new();
    private readonly System.Collections.Generic.HashSet<uint> _tnsIgnoredLoggedTracks = new();

    /// <summary>
    /// Returns the cached AAC-LC decoder for a track, creating it on first use from the track's
    /// DecoderConfigData. Caches a null entry (and does not retry) for tracks that are not AAC or
    /// whose config/object-type/channel-layout is unsupported, so unsupported tracks fail fast
    /// without re-parsing on every sample.
    /// </summary>
    private AacLcDecoder? GetOrCreateAacDecoderLocked(uint trackIndex)
    {
        if (_aacDecoders.TryGetValue(trackIndex, out var cached))
            return cached;

        AacLcDecoder? decoder = null;

        if (_currentContainer != null && trackIndex < _currentContainer.Tracks.Count)
        {
            var track = _currentContainer.Tracks[(int)trackIndex];
            if (track.TrackType == Mp4TrackType.Audio &&
                string.Equals(track.CodecFourCc, "mp4a", StringComparison.OrdinalIgnoreCase))
            {
                var config = AudioSpecificConfig.Parse(track.DecoderConfigData, out var error);
                if (config != null && config.AudioObjectType == 2 && !config.HasSbrExtension)
                {
                    try
                    {
                        decoder = new AacLcDecoder(config);
                    }
                    catch (NotSupportedException ex)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"AAC decoder unsupported for track {trackIndex}: {ex.Message}");
                    }
                }
                else if (error != null)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"AudioSpecificConfig parse failed for track {trackIndex}: {error}");
                }
            }
        }

        _aacDecoders[trackIndex] = decoder;
        return decoder;
    }

    public void Dispose()
    {
        Close();
    }

    public string GetStatus()
    {
        lock (_lockObj)
        {
            return _isOpen ? $"Open: {_currentFilePath}" : "Closed";
        }
    }
}
