namespace OPOP.Core.Audio.Aac;

/// <summary>
/// Scalefactor-band (SFB) boundary tables (ISO/IEC 14496-3 Tables 4.126-4.138): the
/// sample-index offsets that divide the 1024 (long) or 128 (short) spectral coefficients
/// of a window into scalefactor bands, per sampling-frequency-index. These are
/// structural/spec-defined integer tables (not Huffman codes) but are just as
/// safety-critical to get exactly right, since an off-by-one offset silently misaligns
/// every scale-factor and spectral decode downstream. They are intentionally left
/// unpopulated here (rather than guessed) pending the same clean-room numeric
/// transcription called out for <see cref="SpectralHuffman"/>.
/// </summary>
public static class ScaleFactorBandOffsets
{
    /// <summary>
    /// Long-window (1024-sample) SFB offsets indexed by samplingFrequencyIndex (0-11,
    /// matching <see cref="AudioSpecificConfig.SamplingFrequencyIndex"/>). Each entry's
    /// final value equals 1024 (the end boundary) and length equals num_swb_long[idx] + 1.
    /// Source: ISO/IEC 14496-3 Tables 4.86-4.93 (swb_offset_long_window).
    /// </summary>
    // Source: FFmpeg libavcodec/aactab.h (swb_offset_1024_*), itself a direct numeric
    // transcription of ISO/IEC 14496-3 Tables 4.126-4.138 (swb_offset_long_window).
    // These are structural/spec-defined integer constants (not copyrightable creative
    // expression) and are reproduced identically across every independent AAC decoder
    // (FAAD2, SharpJaad, the ISO reference software, etc). Per the spec, several
    // sampling-frequency indices alias the same underlying table:
    //   88200 Hz shares the 96000 Hz table; 44100 Hz shares the 48000 Hz table;
    //   22050 Hz shares the 24000 Hz table; 12000/11025 Hz share the 16000 Hz table.
    private static readonly int[] Long96000 = { 0, 4, 8, 12, 16, 20, 24, 28, 32, 36, 40, 44, 48, 52, 56, 64, 72, 80, 88, 96, 108, 120, 132, 144, 156, 172, 188, 212, 240, 276, 320, 384, 448, 512, 576, 640, 704, 768, 832, 896, 960, 1024 };
    private static readonly int[] Long64000 = { 0, 4, 8, 12, 16, 20, 24, 28, 32, 36, 40, 44, 48, 52, 56, 64, 72, 80, 88, 100, 112, 124, 140, 156, 172, 192, 216, 240, 268, 304, 344, 384, 424, 464, 504, 544, 584, 624, 664, 704, 744, 784, 824, 864, 904, 944, 984, 1024 };
    private static readonly int[] Long48000 = { 0, 4, 8, 12, 16, 20, 24, 28, 32, 36, 40, 48, 56, 64, 72, 80, 88, 96, 108, 120, 132, 144, 160, 176, 196, 216, 240, 264, 292, 320, 352, 384, 416, 448, 480, 512, 544, 576, 608, 640, 672, 704, 736, 768, 800, 832, 864, 896, 928, 1024 };
    private static readonly int[] Long32000 = { 0, 4, 8, 12, 16, 20, 24, 28, 32, 36, 40, 48, 56, 64, 72, 80, 88, 96, 108, 120, 132, 144, 160, 176, 196, 216, 240, 264, 292, 320, 352, 384, 416, 448, 480, 512, 544, 576, 608, 640, 672, 704, 736, 768, 800, 832, 864, 896, 928, 960, 992, 1024 };
    private static readonly int[] Long24000 = { 0, 4, 8, 12, 16, 20, 24, 28, 32, 36, 40, 44, 52, 60, 68, 76, 84, 92, 100, 108, 116, 124, 136, 148, 160, 172, 188, 204, 220, 240, 260, 284, 308, 336, 364, 396, 432, 468, 508, 552, 600, 652, 704, 768, 832, 896, 960, 1024 };
    private static readonly int[] Long16000 = { 0, 8, 16, 24, 32, 40, 48, 56, 64, 72, 80, 88, 100, 112, 124, 136, 148, 160, 172, 184, 196, 212, 228, 244, 260, 280, 300, 320, 344, 368, 396, 424, 456, 492, 532, 572, 616, 664, 716, 772, 832, 896, 960, 1024 };
    private static readonly int[] Long8000 = { 0, 12, 24, 36, 48, 60, 72, 84, 96, 108, 120, 132, 144, 156, 172, 188, 204, 220, 236, 252, 268, 288, 308, 328, 348, 372, 396, 420, 448, 476, 508, 544, 580, 620, 664, 712, 764, 820, 880, 944, 1024 };

    public static readonly int[][] Long =
    {
        /* 0: 96000 Hz */ Long96000,
        /* 1: 88200 Hz */ Long96000,
        /* 2: 64000 Hz */ Long64000,
        /* 3: 48000 Hz */ Long48000,
        /* 4: 44100 Hz */ Long48000,
        /* 5: 32000 Hz */ Long32000,
        /* 6: 24000 Hz */ Long24000,
        /* 7: 22050 Hz */ Long24000,
        /* 8: 16000 Hz */ Long16000,
        /* 9: 12000 Hz */ Long16000,
        /* 10: 11025 Hz */ Long16000,
        /* 11: 8000 Hz */ Long8000,
    };

    /// <summary>
    /// Short-window (128-sample) SFB offsets indexed by samplingFrequencyIndex. Each
    /// entry's final value equals 128 and length equals num_swb_short[idx] + 1.
    /// Source: FFmpeg libavcodec/aactab.h (swb_offset_128_*), a direct numeric
    /// transcription of ISO/IEC 14496-3 Tables 4.126-4.138 (swb_offset_short_window).
    /// Per FFmpeg's own source comment, 64000 Hz intentionally reuses the 96000 Hz
    /// short table (there is no distinct swb_offset_128_64 in the spec/reference
    /// decoders), matching the aliasing already used for the long-window tables above.
    /// </summary>
    private static readonly int[] Short96000 = { 0, 4, 8, 12, 16, 20, 24, 32, 40, 48, 64, 92, 128 };
    private static readonly int[] Short48000 = { 0, 4, 8, 12, 16, 20, 28, 36, 44, 56, 68, 80, 96, 112, 128 };
    private static readonly int[] Short24000 = { 0, 4, 8, 12, 16, 20, 24, 28, 36, 44, 52, 64, 76, 92, 108, 128 };
    private static readonly int[] Short16000 = { 0, 4, 8, 12, 16, 20, 24, 28, 32, 40, 48, 60, 72, 88, 108, 128 };
    private static readonly int[] Short8000 = { 0, 4, 8, 12, 16, 20, 24, 28, 36, 44, 52, 60, 72, 88, 108, 128 };

    public static readonly int[][] Short =
    {
        /* 0: 96000 Hz */ Short96000,
        /* 1: 88200 Hz */ Short96000,
        /* 2: 64000 Hz */ Short96000,
        /* 3: 48000 Hz */ Short48000,
        /* 4: 44100 Hz */ Short48000,
        /* 5: 32000 Hz */ Short48000,
        /* 6: 24000 Hz */ Short24000,
        /* 7: 22050 Hz */ Short24000,
        /* 8: 16000 Hz */ Short16000,
        /* 9: 12000 Hz */ Short16000,
        /* 10: 11025 Hz */ Short16000,
        /* 11: 8000 Hz */ Short8000,
    };

    public static bool IsPopulated(int samplingFrequencyIndex, bool shortWindow)
    {
        if (samplingFrequencyIndex < 0 || samplingFrequencyIndex >= 12)
        {
            return false;
        }

        var table = shortWindow ? Short : Long;
        return table[samplingFrequencyIndex] is { Length: > 0 };
    }

    public static int[] Get(int samplingFrequencyIndex, bool shortWindow)
    {
        if (!IsPopulated(samplingFrequencyIndex, shortWindow))
        {
            throw new HuffmanDecodeException(
                $"ScaleFactorBandOffsets.{(shortWindow ? "Short" : "Long")}[{samplingFrequencyIndex}] has not been populated yet.");
        }

        var offsets = (shortWindow ? Short : Long)[samplingFrequencyIndex]!;
        var expectedEnd = shortWindow ? 128 : 1024;
        var actualEnd = offsets[^1];
        if (actualEnd != expectedEnd)
        {
            throw new HuffmanDecodeException(
                $"ScaleFactorBandOffsets.{(shortWindow ? "Short" : "Long")}[{samplingFrequencyIndex}] ends at {actualEnd}, " +
                $"expected {expectedEnd}; table is corrupt and must not be used for decode.");
        }

        return offsets;
    }
}
