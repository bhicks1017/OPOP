using System;

namespace OPOP.Core.Audio.Aac;

/// <summary>
/// Parses the MPEG-4 AudioSpecificConfig structure (ISO/IEC 14496-3, section 1.6.2.1)
/// as extracted from an MP4/MOV 'esds' box decoder-config field. This gives the decoder
/// the sample rate and channel layout needed to interpret raw AAC access units.
/// </summary>
public sealed class AudioSpecificConfig
{
    // ISO/IEC 14496-3 Table 1.16 - samplingFrequencyIndex lookup.
    private static readonly int[] SampleRateTable =
    {
        96000, 88200, 64000, 48000, 44100, 32000,
        24000, 22050, 16000, 12000, 11025, 8000, 7350,
        0, 0, 0 // 13-15 reserved / escape value
    };

    /// <summary>AAC Audio Object Type (2 = AAC-LC is the only one currently supported for decode).</summary>
    public int AudioObjectType { get; private set; }

    /// <summary>Index into the standard sampling frequency table, or 0x0F if an explicit rate follows.</summary>
    public int SamplingFrequencyIndex { get; private set; }

    /// <summary>Resolved sample rate in Hz.</summary>
    public int SampleRate { get; private set; }

    /// <summary>Channel configuration per ISO/IEC 14496-3 Table 1.19 (1=mono, 2=stereo, etc).</summary>
    public int ChannelConfiguration { get; private set; }

    /// <summary>Resolved output channel count.</summary>
    public int ChannelCount { get; private set; }

    /// <summary>True if SBR/PS extension flags were detected (HE-AAC) - unsupported by the LC decoder.</summary>
    public bool HasSbrExtension { get; private set; }

    /// <summary>
    /// Parses a raw AudioSpecificConfig byte buffer. Returns null (with an error message) if the
    /// buffer is malformed or empty. Detects object types this decoder cannot handle so callers
    /// can fall back safely instead of attempting unsupported decode.
    /// </summary>
    public static AudioSpecificConfig? Parse(byte[]? data, out string? errorMessage)
    {
        errorMessage = null;

        if (data == null || data.Length < 2)
        {
            errorMessage = "AudioSpecificConfig buffer is missing or too short (need at least 2 bytes).";
            return null;
        }

        try
        {
            var reader = new BitReader(data);
            var config = new AudioSpecificConfig
            {
                AudioObjectType = ReadAudioObjectType(reader)
            };

            config.SamplingFrequencyIndex = (int)reader.ReadBits(4);
            if (config.SamplingFrequencyIndex == 0x0F)
            {
                if (!reader.HasBits(24))
                {
                    errorMessage = "AudioSpecificConfig: truncated explicit sampling frequency.";
                    return null;
                }

                config.SampleRate = (int)reader.ReadBits(24);
            }
            else if (config.SamplingFrequencyIndex >= 0 && config.SamplingFrequencyIndex < SampleRateTable.Length)
            {
                config.SampleRate = SampleRateTable[config.SamplingFrequencyIndex];
            }

            if (config.SampleRate <= 0)
            {
                errorMessage = $"AudioSpecificConfig: unsupported/reserved samplingFrequencyIndex {config.SamplingFrequencyIndex}.";
                return null;
            }

            config.ChannelConfiguration = (int)reader.ReadBits(4);
            config.ChannelCount = ResolveChannelCount(config.ChannelConfiguration);
            if (config.ChannelCount <= 0)
            {
                errorMessage = $"AudioSpecificConfig: unsupported channelConfiguration {config.ChannelConfiguration} (program-config-element layouts not yet supported).";
                return null;
            }

            // Audio object types 5 (SBR) and 29 (PS) indicate HE-AAC extensions, which this
            // LC-only decoder does not support. A full parser would check extensionAudioObjectType
            // after the GASpecificConfig, but the explicit object type check below already flags
            // the common HE-AAC-signaled case so callers can fall back to ffmpeg.
            config.HasSbrExtension = config.AudioObjectType == 5 || config.AudioObjectType == 29;

            if (config.AudioObjectType != 2)
            {
                errorMessage = $"AudioSpecificConfig: audioObjectType {config.AudioObjectType} is not AAC-LC (2); unsupported by custom decoder.";
                return null;
            }

            return config;
        }
        catch (Exception ex)
        {
            errorMessage = $"AudioSpecificConfig parse error: {ex.Message}";
            return null;
        }
    }

    private static int ReadAudioObjectType(BitReader reader)
    {
        var objectType = (int)reader.ReadBits(5);
        if (objectType == 31)
        {
            // Escape value: audioObjectType = 32 + 6-bit extension.
            objectType = 32 + (int)reader.ReadBits(6);
        }

        return objectType;
    }

    private static int ResolveChannelCount(int channelConfiguration)
    {
        return channelConfiguration switch
        {
            1 => 1, // mono
            2 => 2, // stereo (L, R)
            3 => 3, // L, R, C (not decodable to stereo output without downmix; flagged upstream if needed)
            4 => 4,
            5 => 5,
            6 => 6,
            7 => 8,
            0 => -1, // channelConfiguration 0 requires a program_config_element; not yet supported
            _ => -1
        };
    }
}
