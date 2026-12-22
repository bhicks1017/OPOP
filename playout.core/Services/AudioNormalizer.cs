using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OPOP.Core.Services;

/// <summary>
/// Audio normalization and dynamic range compression service.
/// Supports two modes:
/// 1. Typical Audio Normalization: Peak normalization (0dBFS) for consistent playback levels
/// 2. Dynamic Range Compression: Attack/release envelope for extreme audio ranges (loud/quiet transitions)
/// 
/// Used for both live NDI feeds (ApplyLiveOutputProcessing) and video clip playback (PlaybackService).
/// </summary>
public class AudioNormalizer
{
    public enum NormalizationMode
    {
        Disabled = 0,
        TypicalAudio = 1,      // Peak normalization (0dBFS)
        DynamicCompression = 2  // Compressor with attack/release for extreme ranges
    }

    public class NormalizationState
    {
        public NormalizationMode Mode { get; set; } = NormalizationMode.Disabled;
        public float TargetLevelDb { get; set; } = -6f;  // Target output level in dB (default: -6dBFS)

        // Dynamic compression parameters
        public float CompressionThreshold { get; set; } = -20f;  // dB above this are compressed
        public float CompressionRatio { get; set; } = 4f;       // Compression ratio (e.g., 4:1)
        public int AttackMs { get; set; } = 5;                   // Milliseconds to reach full compression
        public int ReleaseMs { get; set; } = 100;                // Milliseconds to release compression

        // State tracking
        public float CurrentGainDb { get; set; } = 0f;
        public float PeakSampleLevel { get; set; } = 0f;
        public int SampleRate { get; set; } = 48000;
        public uint Channels { get; set; } = 2;
    }

    private readonly NormalizationState _state;
    private float _compressorGainDb = 0f;
    private int _attackSamples;
    private int _releaseSamples;
    private readonly object _lockObj = new object();

    public AudioNormalizer(int sampleRate = 48000, uint channels = 2)
    {
        _state = new NormalizationState
        {
            SampleRate = sampleRate,
            Channels = channels
        };
        RecalculateEnveloperates(sampleRate);
    }

    /// <summary>
    /// Enable/disable normalization or switch modes.
    /// </summary>
    public void SetMode(NormalizationMode mode, float targetLevelDb = -6f)
    {
        lock (_lockObj)
        {
            _state.Mode = mode;
            _state.TargetLevelDb = targetLevelDb;
            _compressorGainDb = 0f;  // Reset compressor on mode change
        }
    }

    /// <summary>
    /// Configure dynamic compression parameters.
    /// </summary>
    public void SetCompressionParams(float thresholdDb, float ratio, int attackMs, int releaseMs)
    {
        lock (_lockObj)
        {
            _state.CompressionThreshold = thresholdDb;
            _state.CompressionRatio = Math.Max(1f, ratio);
            _state.AttackMs = Math.Max(1, attackMs);
            _state.ReleaseMs = Math.Max(10, releaseMs);
            RecalculateEnveloperates(_state.SampleRate);
        }
    }

    /// <summary>
    /// Recalculate attack/release ramp rates in samples based on sample rate.
    /// </summary>
    private void RecalculateEnveloperates(int sampleRate)
    {
        _attackSamples = Math.Max(1, (sampleRate * _state.AttackMs) / 1000);
        _releaseSamples = Math.Max(1, (sampleRate * _state.ReleaseMs) / 1000);
    }

    /// <summary>
    /// Normalize a block of PCM audio samples (32-bit float or 16-bit int).
    /// Supports mono and stereo (and multi-channel via channel count parameter).
    /// </summary>
    public void NormalizeBlock(float[] samples, uint channelCount = 2)
    {
        if (samples == null || samples.Length == 0)
            return;

        lock (_lockObj)
        {
            if (_state.Mode == NormalizationMode.Disabled)
                return;

            if (_state.Mode == NormalizationMode.TypicalAudio)
            {
                NormalizeTypical(samples, channelCount);
            }
            else if (_state.Mode == NormalizationMode.DynamicCompression)
            {
                NormalizeDynamic(samples, channelCount);
            }
        }
    }

    /// <summary>
    /// Normalize 16-bit PCM audio samples to normalized float range.
    /// </summary>
    public void NormalizeBlock(short[] samples, uint channelCount = 2)
    {
        if (samples == null || samples.Length == 0)
            return;

        // Convert to float, normalize, and convert back
        float[] floatSamples = ConvertInt16ToFloat(samples);
        NormalizeBlock(floatSamples, channelCount);
        ConvertFloatToInt16(floatSamples, samples);
    }

    /// <summary>
    /// Typical audio normalization: peak-based amplitude scaling.
    /// Finds the peak Sample in the block and scales all samples to target level.
    /// </summary>
    private void NormalizeTypical(float[] samples, uint channelCount)
    {
        // Find peak level in this block
        float peakLevel = 0f;
        foreach (var sample in samples)
        {
            float absSample = Math.Abs(sample);
            if (absSample > peakLevel)
                peakLevel = absSample;
        }

        _state.PeakSampleLevel = peakLevel;

        if (peakLevel < 0.00001f)
            return; // Silent block; no need to normalize

        // Calculate gain to bring peak to target level
        // targetLevel is in dB, peakLevel is linear (0.0 to 1.0)
        float targetLinear = DbToLinear(_state.TargetLevelDb);
        float gainLinear = targetLinear / peakLevel;
        _state.CurrentGainDb = LinearToDb(gainLinear);

        // Apply gain
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = Math.Clamp(samples[i] * gainLinear, -1f, 1f);
        }
    }

    /// <summary>
    /// Dynamic range compression: attack/release envelope for extreme ranges.
    /// Detects levels above threshold, applies compressor with attack/release ramp.
    /// Useful for mixed audio with very quiet and very loud segments.
    /// </summary>
    private void NormalizeDynamic(float[] samples, uint channelCount)
    {
        float thresholdLinear = DbToLinear(_state.CompressionThreshold);
        float ratio = _state.CompressionRatio;
        int samplesPerChannel = samples.Length / (int)channelCount;

        for (int ch = 0; ch < channelCount; ch++)
        {
            for (int s = 0; s < samplesPerChannel; s++)
            {
                int sampleIdx = s * (int)channelCount + ch;
                float sample = samples[sampleIdx];
                float absSample = Math.Abs(sample);

                // Detect if sample exceeds threshold
                if (absSample > thresholdLinear)
                {
                    // Calculate how much above threshold
                    float overDb = LinearToDb(absSample) - _state.CompressionThreshold;

                    // Compute compressed gain (reduces level based on ratio)
                    float targetGainDb = _state.CompressionThreshold + (overDb / ratio);
                    float targetGain = DbToLinear(targetGainDb) / absSample;

                    // Attack: ramp toward compressed gain
                    _compressorGainDb = RampToward(_compressorGainDb, LinearToDb(targetGain), 
                        _attackSamples, _attackSamples);
                }
                else
                {
                    // Release: ramp back to unity (0 dB)
                    _compressorGainDb = RampToward(_compressorGainDb, 0f, 
                        _releaseSamples, _releaseSamples);
                }

                // Apply current compressor gain
                float gainLinear = DbToLinear(_compressorGainDb);
                samples[sampleIdx] = Math.Clamp(sample * gainLinear, -1f, 1f);
            }
        }

        _state.CurrentGainDb = _compressorGainDb;
    }

    /// <summary>
    /// Ramp a value toward a target with exponential ramp rate (prevents clicks).
    /// </summary>
    private float RampToward(float current, float target, int rampSamples, int totalSamples)
    {
        if (Math.Abs(current - target) < 0.0001f)
            return target;

        float rampFactor = 1f / rampSamples;
        return current + (target - current) * rampFactor;
    }

    /// <summary>
    /// Get current normalization state for diagnostics/UI.
    /// </summary>
    public NormalizationState GetState()
    {
        lock (_lockObj)
        {
            return new NormalizationState
            {
                Mode = _state.Mode,
                TargetLevelDb = _state.TargetLevelDb,
                CompressionThreshold = _state.CompressionThreshold,
                CompressionRatio = _state.CompressionRatio,
                AttackMs = _state.AttackMs,
                ReleaseMs = _state.ReleaseMs,
                CurrentGainDb = _state.CurrentGainDb,
                PeakSampleLevel = _state.PeakSampleLevel,
                SampleRate = _state.SampleRate,
                Channels = _state.Channels
            };
        }
    }

    /// <summary>
    /// Analyze a block of audio to recommend compression settings.
    /// Returns suggested threshold and ratio based on detected peak and RMS.
    /// </summary>
    public (float suggestedThresholdDb, float suggestedRatio) AnalyzeAudioBlock(float[] samples)
    {
        if (samples == null || samples.Length == 0)
            return (-20f, 4f);

        float peak = 0f;
        float rms = 0f;

        // Calculate peak and RMS
        foreach (var sample in samples)
        {
            float abs = Math.Abs(sample);
            if (abs > peak) peak = abs;
            rms += abs * abs;
        }

        rms = (float)Math.Sqrt(rms / samples.Length);

        // Convert to dB for analysis
        float peakDb = LinearToDb(Math.Max(peak, 0.00001f));
        float rmsDb = LinearToDb(Math.Max(rms, 0.00001f));

        // Suggest threshold midway between RMS and peak
        float suggestedThreshold = (rmsDb + peakDb) / 2f;

        // Suggest ratio based on dynamic range
        float dynamicRange = peakDb - rmsDb;
        float suggestedRatio = dynamicRange > 12f ? 8f : dynamicRange > 6f ? 4f : 2f;

        return (suggestedThreshold, suggestedRatio);
    }

    /// <summary>
    /// Convert 16-bit PCM samples to normalized float (-1.0 to 1.0).
    /// </summary>
    private float[] ConvertInt16ToFloat(short[] samples)
    {
        float[] floats = new float[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            floats[i] = samples[i] / 32768f;
        }
        return floats;
    }

    /// <summary>
    /// Convert normalized float samples back to 16-bit PCM.
    /// </summary>
    private void ConvertFloatToInt16(float[] floats, short[] samples)
    {
        for (int i = 0; i < floats.Length && i < samples.Length; i++)
        {
            float clamped = Math.Clamp(floats[i], -1f, 1f);
            samples[i] = (short)(clamped * 32767f);
        }
    }

    /// <summary>
    /// Convert linear amplitude (0.0-1.0) to dB scale.
    /// </summary>
    private float LinearToDb(float linear)
    {
        if (linear <= 0.00001f)
            return -96f;  // Silence floor
        return 20f * (float)Math.Log10(linear);
    }

    /// <summary>
    /// Convert dB scale back to linear amplitude (0.0-1.0).
    /// </summary>
    private float DbToLinear(float db)
    {
        return (float)Math.Pow(10f, db / 20f);
    }

    /// <summary>
    /// Reset compressor state (e.g., on stream discontinuity or file boundary).
    /// </summary>
    public void Reset()
    {
        lock (_lockObj)
        {
            _compressorGainDb = 0f;
            _state.CurrentGainDb = 0f;
            _state.PeakSampleLevel = 0f;
        }
    }

    public string GetDiagnostics()
    {
        lock (_lockObj)
        {
            return $"AudioNormalizer: Mode={_state.Mode}, " +
                   $"TargetLevel={_state.TargetLevelDb}dB, " +
                   $"CurrentGain={_state.CurrentGainDb:F2}dB, " +
                   $"PeakLevel={_state.PeakSampleLevel:F4}, " +
                   $"Compression=Threshold:{_state.CompressionThreshold}dB Ratio:{_state.CompressionRatio}:1 " +
                   $"Attack:{_state.AttackMs}ms Release:{_state.ReleaseMs}ms";
        }
    }
}
