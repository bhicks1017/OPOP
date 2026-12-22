using System;

namespace OPOP.Core.Audio.Aac;

/// <summary>Mono or stereo PCM output for one decoded AAC frame (1024 samples per channel).</summary>
public sealed class AacFrame
{
    public float[] Left { get; }
    public float[]? Right { get; }
    public int SampleRate { get; }
    public int ChannelCount { get; }

    /// <summary>
    /// True if any ics_info() in this frame set predictor_data_present (a Main-profile-only tool)
    /// but the predictor gain itself was not applied, since no predictor state machine is
    /// implemented. See <see cref="IcsInfo.PredictorDataPresentIgnored"/>. Exposed here purely for
    /// one-time diagnostic logging by callers.
    /// </summary>
    public bool PredictorDataPresentIgnored { get; init; }

    /// <summary>
    /// True if any channel in this frame had tns_data_present set but the TNS noise-shaping
    /// filter itself was not applied (bits were still consumed correctly to stay in sync). See
    /// <see cref="ChannelElementParser"/>/<see cref="TnsData"/>. Exposed here purely for
    /// one-time diagnostic logging by callers.
    /// </summary>
    public bool TnsDataPresentIgnored { get; init; }

    public AacFrame(float[] left, float[]? right, int sampleRate)
    {
        Left = left;
        Right = right;
        SampleRate = sampleRate;
        ChannelCount = right == null ? 1 : 2;
    }
}

/// <summary>
/// Top-level AAC-LC raw_data_block decoder for mono/channel-pair streams, per the
/// scope decision to support common mono/stereo AAC-LC first (no TNS, no PCE/multi
/// -element programs, no SBR/PS). Consumes one raw AAC access unit (no ADTS header)
/// plus the stream's <see cref="AudioSpecificConfig"/>, and produces one frame of PCM.
/// </summary>
public sealed class AacLcDecoder
{
    private readonly AudioSpecificConfig _config;
    private readonly OverlapAddState _left = new();
    private OverlapAddState? _right;

    public AacLcDecoder(AudioSpecificConfig config)
    {
        if (config.AudioObjectType != 2)
        {
            throw new NotSupportedException("AacLcDecoder only supports AAC-LC (audioObjectType 2).");
        }

        if (config.ChannelCount != 1 && config.ChannelCount != 2)
        {
            throw new NotSupportedException(
                $"AacLcDecoder only supports mono/stereo (got channelCount={config.ChannelCount}); multichannel is not yet implemented.");
        }

        _config = config;
        if (config.ChannelCount == 2)
        {
            _right = new OverlapAddState();
        }
    }

    /// <summary>Decodes one raw_data_block access unit into a frame of PCM samples.</summary>
    public AacFrame DecodeFrame(byte[] accessUnit)
    {
        var reader = new BitReader(accessUnit);

        while (true)
        {
            var id = (SyntacticElement)reader.ReadBits(3);

            switch (id)
            {
                case SyntacticElement.SingleChannelElement:
                    return DecodeSingleChannelElement(reader);

                case SyntacticElement.ChannelPairElement:
                    return DecodeChannelPairElement(reader);

                case SyntacticElement.EndOfFrame:
                    throw new InvalidOperationException("Reached end_of_frame before decoding any audio element.");

                case SyntacticElement.FillElement:
                case SyntacticElement.DataStreamElement:
                    SkipDataOrFillElement(reader);
                    break;

                default:
                    throw new NotSupportedException(
                        $"Syntactic element {id} is not supported by the mono/stereo AAC-LC decoder.");
            }
        }
    }

    private AacFrame DecodeSingleChannelElement(BitReader reader)
    {
        reader.SkipBits(4); // element_instance_tag
        var spectrum = ChannelElementParser.ParseIndividualChannelStream(
            reader, commonWindow: false, _config.SamplingFrequencyIndex);

        var pcm = DecodeChannelToPcm(spectrum, _left);
        return new AacFrame(pcm, null, _config.SampleRate)
        {
            PredictorDataPresentIgnored = spectrum.Ics.PredictorDataPresentIgnored,
            TnsDataPresentIgnored = spectrum.TnsDataPresentIgnored
        };
    }

    private AacFrame DecodeChannelPairElement(BitReader reader)
    {
        if (_right == null)
        {
            throw new InvalidOperationException("Encountered channel_pair_element but decoder was initialized as mono.");
        }

        reader.SkipBits(4); // element_instance_tag
        var commonWindow = reader.ReadBit();

        IcsInfo? sharedIcs = null;
        var msMaskPresent = 0;
        bool[,]? msUsed = null;

        if (commonWindow)
        {
            sharedIcs = IcsInfo.Parse(reader, commonWindow: true, out var icsError);
            if (icsError != null)
            {
                throw new NotSupportedException(icsError);
            }

            msMaskPresent = (int)reader.ReadBits(2);
            if (msMaskPresent == 1)
            {
                msUsed = new bool[sharedIcs.NumWindowGroups, sharedIcs.MaxSfb];
                for (var g = 0; g < sharedIcs.NumWindowGroups; g++)
                {
                    for (var sfb = 0; sfb < sharedIcs.MaxSfb; sfb++)
                    {
                        msUsed[g, sfb] = reader.ReadBit();
                    }
                }
            }
            else if (msMaskPresent == 2)
            {
                throw new NotSupportedException(
                    "ms_mask_present == 2 (all-bands MS) handling is not yet implemented.");
            }
        }

        var left = ChannelElementParser.ParseIndividualChannelStream(
            reader, commonWindow, _config.SamplingFrequencyIndex, sharedIcs);
        var right = ChannelElementParser.ParseIndividualChannelStream(
            reader, commonWindow, _config.SamplingFrequencyIndex, sharedIcs);

        if (msMaskPresent == 1 && msUsed != null)
        {
            ApplyMidSideStereo(left, right, msUsed, _config.SamplingFrequencyIndex);
        }

        var leftPcm = DecodeChannelToPcm(left, _left);
        var rightPcm = DecodeChannelToPcm(right, _right);

        return new AacFrame(leftPcm, rightPcm, _config.SampleRate)
        {
            PredictorDataPresentIgnored =
                left.Ics.PredictorDataPresentIgnored || right.Ics.PredictorDataPresentIgnored,
            TnsDataPresentIgnored = left.TnsDataPresentIgnored || right.TnsDataPresentIgnored
        };
    }

    /// <summary>
    /// Applies M/S (mid/side) stereo decoupling in-place per scalefactor band
    /// (ISO/IEC 14496-3 section 4.6.8.1): mid = left (as coded), side = right (as
    /// coded); reconstructed L = mid + side, R = mid - side, each scaled by 0.5... the
    /// AAC-LC convention is unscaled sum/difference (no 0.5 factor) since the encoder
    /// already accounts for it in scale factors.
    /// </summary>
    private static void ApplyMidSideStereo(ChannelSpectrum left, ChannelSpectrum right, bool[,] msUsed, int samplingFrequencyIndex)
    {
        var sfbOffsets = ScaleFactorBandOffsets.Get(samplingFrequencyIndex, left.Ics.IsShortBlock);

        for (var w = 0; w < left.Windows.Length; w++)
        {
            var groupIndex = ResolveGroupIndexForWindow(left.Ics, w);

            for (var sfb = 0; sfb < left.Ics.MaxSfb; sfb++)
            {
                if (!msUsed[groupIndex, sfb])
                {
                    continue;
                }

                var start = sfbOffsets[sfb];
                var end = sfbOffsets[sfb + 1];

                for (var i = start; i < end; i++)
                {
                    var mid = left.Windows[w][i];
                    var side = right.Windows[w][i];
                    left.Windows[w][i] = mid + side;
                    right.Windows[w][i] = mid - side;
                }
            }
        }
    }

    private static int ResolveGroupIndexForWindow(IcsInfo ics, int windowIndex)
    {
        var cursor = 0;
        for (var g = 0; g < ics.NumWindowGroups; g++)
        {
            cursor += ics.WindowGroupLength[g];
            if (windowIndex < cursor)
            {
                return g;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(windowIndex));
    }

    private static float[] DecodeChannelToPcm(ChannelSpectrum spectrum, OverlapAddState overlapState)
    {
        if (spectrum.Ics.IsShortBlock)
        {
            return overlapState.ProcessShortBlocks(spectrum.Windows);
        }

        return overlapState.ProcessLongBlock(spectrum.Windows[0]);
    }

    private static void SkipDataOrFillElement(BitReader reader)
    {
        reader.SkipBits(4); // element_instance_tag
        var count = (int)reader.ReadBits(4);
        if (count == 15)
        {
            var escCount = (int)reader.ReadBits(8);
            count += escCount - 1;
        }

        reader.SkipBits(count * 8);
    }
}
