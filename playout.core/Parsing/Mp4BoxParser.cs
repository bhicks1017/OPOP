using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace OPOP.Core.Parsing;

/// <summary>
/// In-house parser for MP4 and MOV containers (ISO-BMFF family). Pure managed C#,
/// no native library or external SDK dependency - safe to distribute.
///
/// Parses the box hierarchy to produce track metadata and flattened per-track
/// sample tables (offset/size/timestamp/keyframe) suitable for raw elementary
/// stream extraction. Actual audio/video codec decoding is out of scope here;
/// decoder configuration blobs (avcC/hvcC/esds) are captured as opaque bytes
/// for handoff to an external decoder.
/// </summary>
public sealed class Mp4BoxParser
{
    /// <summary>
    /// Detects whether the given file is an MP4 or MOV container by inspecting
    /// the leading box structure (ftyp) rather than relying solely on extension.
    /// </summary>
    public static Mp4ContainerFormat DetectFormat(string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext != ".mp4" && ext != ".m4v" && ext != ".mov")
            return Mp4ContainerFormat.Unknown;

        try
        {
            using var reader = new Mp4BoxReader(filePath);
            var first = reader.ReadBoxHeader(0);
            if (first == null)
                return Mp4ContainerFormat.Unknown;

            var box = first.Value;
            if (box.Type != "ftyp" && box.Type != "moov" && box.Type != "mdat" && box.Type != "free" && box.Type != "wide")
                return Mp4ContainerFormat.Unknown;

            string majorBrand = TryReadMajorBrand(reader, filePath);
            if (!string.IsNullOrEmpty(majorBrand) && majorBrand.TrimEnd().Equals("qt", StringComparison.OrdinalIgnoreCase))
                return Mp4ContainerFormat.Mov;

            return ext == ".mov" ? Mp4ContainerFormat.Mov : Mp4ContainerFormat.Mp4;
        }
        catch
        {
            return Mp4ContainerFormat.Unknown;
        }
    }

    private static string TryReadMajorBrand(Mp4BoxReader reader, string filePath)
    {
        foreach (var box in reader.EnumerateTopLevelBoxes())
        {
            if (box.Type == "ftyp")
            {
                byte[] payload = reader.ReadPayload(box);
                if (payload.Length >= 4)
                    return Encoding.ASCII.GetString(payload, 0, 4);
            }

            // Only need to inspect the first couple of boxes to find ftyp; bail out early otherwise.
            if (box.Type != "ftyp" && box.Type != "free" && box.Type != "wide")
                break;
        }

        return string.Empty;
    }

    /// <summary>
    /// Fully parses the container: ftyp brand, movie header, all tracks (video/audio),
    /// and flattened sample tables ready for sample extraction.
    /// </summary>
    public Mp4ContainerInfo Parse(string filePath)
    {
        var info = new Mp4ContainerInfo { FilePath = filePath };

        if (!File.Exists(filePath))
        {
            info.ErrorMessage = "File not found";
            return info;
        }

        try
        {
            using var reader = new Mp4BoxReader(filePath);

            BoxHeader? moovBox = null;
            string majorBrand = string.Empty;

            foreach (var box in reader.EnumerateTopLevelBoxes())
            {
                if (box.Type == "ftyp")
                {
                    byte[] payload = reader.ReadPayload(box);
                    if (payload.Length >= 4)
                        majorBrand = Encoding.ASCII.GetString(payload, 0, 4);
                }
                else if (box.Type == "moov")
                {
                    moovBox = box;
                }
            }

            info.MajorBrand = majorBrand;
            info.Format = majorBrand.TrimEnd().Equals("qt", StringComparison.OrdinalIgnoreCase)
                ? Mp4ContainerFormat.Mov
                : Mp4ContainerFormat.Mp4;

            if (moovBox == null)
            {
                info.ErrorMessage = "No 'moov' box found - file may be incomplete, corrupted, or not a supported MP4/MOV container.";
                return info;
            }

            ParseMoov(reader, moovBox.Value, info);

            if (info.Tracks.Count == 0 && info.ErrorMessage == null)
                info.ErrorMessage = "No tracks found in 'moov' box.";

            return info;
        }
        catch (Exception ex)
        {
            info.ErrorMessage = $"Parse failure: {ex.Message}";
            return info;
        }
    }

    /// <summary>
    /// Extracts the raw elementary stream bytes for a single sample, by opening the
    /// source file and reading at the sample's recorded offset/size. Intended for
    /// handoff to an external codec/decoder for actual audio/video decode.
    /// </summary>
    public static byte[] ReadSampleData(string filePath, Mp4SampleEntry sample)
    {
        using var reader = new Mp4BoxReader(filePath);
        return reader.ReadSampleData(sample.Offset, sample.Size);
    }

    /// <summary>
    /// Opens the file once and extracts raw elementary stream bytes for every sample
    /// in the given track, in presentation order. Use for bulk extraction; prefer
    /// <see cref="ReadSampleData"/> for one-off reads.
    /// </summary>
    public static IEnumerable<(Mp4SampleEntry Sample, byte[] Data)> ReadAllSampleData(string filePath, Mp4TrackInfo track)
    {
        using var reader = new Mp4BoxReader(filePath);
        foreach (var sample in track.Samples)
            yield return (sample, reader.ReadSampleData(sample.Offset, sample.Size));
    }

    private static void ParseMoov(Mp4BoxReader reader, BoxHeader moov, Mp4ContainerInfo info)
    {
        foreach (var child in reader.EnumerateChildren(moov))
        {
            if (child.Type == "mvhd")
            {
                ParseMvhd(reader, child, info);
            }
            else if (child.Type == "trak")
            {
                var track = ParseTrak(reader, child);
                if (track != null)
                    info.Tracks.Add(track);
            }
        }
    }

    private static void ParseMvhd(Mp4BoxReader reader, BoxHeader mvhd, Mp4ContainerInfo info)
    {
        byte[] payload = reader.ReadPayload(mvhd);
        if (payload.Length < 4)
            return;

        byte version = payload[0];
        int offset = 4; // version(1) + flags(3)

        if (version == 1)
        {
            // creation_time(8) + modification_time(8) + timescale(4) + duration(8)
            offset += 16;
            info.MovieTimeScale = ReadU32BE(payload, offset);
            offset += 4;
            info.MovieDurationTicks = (long)ReadU64BE(payload, offset);
        }
        else
        {
            // creation_time(4) + modification_time(4) + timescale(4) + duration(4)
            offset += 8;
            info.MovieTimeScale = ReadU32BE(payload, offset);
            offset += 4;
            info.MovieDurationTicks = ReadU32BE(payload, offset);
        }
    }

    private static Mp4TrackInfo? ParseTrak(Mp4BoxReader reader, BoxHeader trak)
    {
        var track = new Mp4TrackInfo();
        BoxHeader? mdiaBox = null;

        foreach (var child in reader.EnumerateChildren(trak))
        {
            if (child.Type == "tkhd")
            {
                ParseTkhd(reader, child, track);
            }
            else if (child.Type == "mdia")
            {
                mdiaBox = child;
            }
        }

        if (mdiaBox == null)
            return null;

        ParseMdia(reader, mdiaBox.Value, track);

        return track.TrackType == Mp4TrackType.Unknown ? null : track;
    }

    private static void ParseTkhd(Mp4BoxReader reader, BoxHeader tkhd, Mp4TrackInfo track)
    {
        byte[] payload = reader.ReadPayload(tkhd);
        if (payload.Length < 4)
            return;

        byte version = payload[0];
        int offset = 4;

        if (version == 1)
        {
            offset += 16; // creation(8) + modification(8)
            track.TrackId = ReadU32BE(payload, offset);
            offset += 4 + 4; // track_id(4) + reserved(4)
            // duration(8) follows but we rely on mdhd duration instead (track timescale is media timescale)
        }
        else
        {
            offset += 8; // creation(4) + modification(4)
            track.TrackId = ReadU32BE(payload, offset);
            offset += 4 + 4; // track_id(4) + reserved(4)
        }

        // Width/height are fixed-point 16.16 located near the end of tkhd; compute from box length backwards.
        if (payload.Length >= 4)
        {
            int widthOffset = payload.Length - 8;
            int heightOffset = payload.Length - 4;
            if (widthOffset >= 0 && heightOffset >= 0)
            {
                uint widthFixed = ReadU32BE(payload, widthOffset);
                uint heightFixed = ReadU32BE(payload, heightOffset);
                track.Width = widthFixed >> 16;
                track.Height = heightFixed >> 16;
            }
        }
    }

    private static void ParseMdia(Mp4BoxReader reader, BoxHeader mdia, Mp4TrackInfo track)
    {
        BoxHeader? minfBox = null;

        foreach (var child in reader.EnumerateChildren(mdia))
        {
            if (child.Type == "mdhd")
            {
                ParseMdhd(reader, child, track);
            }
            else if (child.Type == "hdlr")
            {
                ParseHdlr(reader, child, track);
            }
            else if (child.Type == "minf")
            {
                minfBox = child;
            }
        }

        if (minfBox != null)
            ParseMinf(reader, minfBox.Value, track);
    }

    private static void ParseMdhd(Mp4BoxReader reader, BoxHeader mdhd, Mp4TrackInfo track)
    {
        byte[] payload = reader.ReadPayload(mdhd);
        if (payload.Length < 4)
            return;

        byte version = payload[0];
        int offset = 4;

        if (version == 1)
        {
            offset += 16; // creation(8) + modification(8)
            track.TimeScale = ReadU32BE(payload, offset);
            offset += 4;
            track.DurationTicks = (long)ReadU64BE(payload, offset);
        }
        else
        {
            offset += 8; // creation(4) + modification(4)
            track.TimeScale = ReadU32BE(payload, offset);
            offset += 4;
            track.DurationTicks = ReadU32BE(payload, offset);
        }
    }

    private static void ParseHdlr(Mp4BoxReader reader, BoxHeader hdlr, Mp4TrackInfo track)
    {
        byte[] payload = reader.ReadPayload(hdlr);
        if (payload.Length < 12)
            return;

        // version(1) + flags(3) + pre_defined(4) + handler_type(4)
        string handlerType = Encoding.ASCII.GetString(payload, 8, 4);
        track.TrackType = handlerType switch
        {
            "vide" => Mp4TrackType.Video,
            "soun" => Mp4TrackType.Audio,
            "sbtl" or "text" or "subt" => Mp4TrackType.Subtitle,
            _ => Mp4TrackType.Unknown
        };
    }

    private static void ParseMinf(Mp4BoxReader reader, BoxHeader minf, Mp4TrackInfo track)
    {
        foreach (var child in reader.EnumerateChildren(minf))
        {
            if (child.Type == "stbl")
            {
                ParseStbl(reader, child, track);
            }
        }
    }

    private static void ParseStbl(Mp4BoxReader reader, BoxHeader stbl, Mp4TrackInfo track)
    {
        List<(uint sampleCount, uint sampleDelta)>? sttsEntries = null;
        List<(uint sampleCount, int sampleOffset)>? cttsEntries = null;
        List<(uint firstChunk, uint samplesPerChunk, uint sampleDescIndex)>? stscEntries = null;
        List<long>? chunkOffsets = null;
        List<uint>? sampleSizes = null;
        uint uniformSampleSize = 0;
        HashSet<uint>? syncSamples = null;

        foreach (var child in reader.EnumerateChildren(stbl))
        {
            switch (child.Type)
            {
                case "stsd":
                    ParseStsd(reader, child, track);
                    break;
                case "stts":
                    sttsEntries = ParseStts(reader, child);
                    break;
                case "ctts":
                    cttsEntries = ParseCtts(reader, child);
                    break;
                case "stsc":
                    stscEntries = ParseStsc(reader, child);
                    break;
                case "stco":
                    chunkOffsets = ParseStco(reader, child);
                    break;
                case "co64":
                    chunkOffsets = ParseCo64(reader, child);
                    break;
                case "stsz":
                    sampleSizes = ParseStsz(reader, child, out uniformSampleSize);
                    break;
                case "stss":
                    syncSamples = ParseStss(reader, child);
                    break;
            }
        }

        if (sttsEntries == null || stscEntries == null || chunkOffsets == null)
            return; // Not enough information to build a sample table for this track.

        track.Samples = BuildSampleTable(
            sttsEntries, cttsEntries, stscEntries, chunkOffsets,
            sampleSizes, uniformSampleSize, syncSamples);
    }

    private static void ParseStsd(Mp4BoxReader reader, BoxHeader stsd, Mp4TrackInfo track)
    {
        byte[] payload = reader.ReadPayload(stsd);
        if (payload.Length < 8)
            return;

        // version(1) + flags(3) + entry_count(4)
        uint entryCount = ReadU32BE(payload, 4);
        if (entryCount == 0 || payload.Length < 16)
            return;

        // First sample entry starts at offset 8: size(4) + format(4) + ...
        int entryOffset = 8;
        if (entryOffset + 8 > payload.Length)
            return;

        uint entrySize = ReadU32BE(payload, entryOffset);
        string format = Encoding.ASCII.GetString(payload, entryOffset + 4, 4);
        track.CodecFourCc = format;

        if (track.TrackType == Mp4TrackType.Video)
        {
            ParseVisualSampleEntry(payload, entryOffset, entrySize, track);
        }
        else if (track.TrackType == Mp4TrackType.Audio)
        {
            ParseAudioSampleEntry(payload, entryOffset, entrySize, track);
        }

        // Try to locate an embedded decoder config box (avcC, hvcC, esds) within this sample entry.
        ExtractDecoderConfig(payload, entryOffset, (int)entrySize, track);
    }

    private static void ParseVisualSampleEntry(byte[] payload, int entryOffset, uint entrySize, Mp4TrackInfo track)
    {
        // VisualSampleEntry layout after size(4)+format(4):
        // reserved(6) + data_reference_index(2) + pre_defined(2) + reserved(2) + pre_defined(12)
        // + width(2) + height(2) + ...
        int baseOffset = entryOffset + 8;
        int widthOffset = baseOffset + 6 + 2 + 2 + 2 + 12;
        int heightOffset = widthOffset + 2;

        if (heightOffset + 2 <= payload.Length)
        {
            track.Width = ReadU16BE(payload, widthOffset);
            track.Height = ReadU16BE(payload, heightOffset);
        }
    }

    private static void ParseAudioSampleEntry(byte[] payload, int entryOffset, uint entrySize, Mp4TrackInfo track)
    {
        // AudioSampleEntry layout after size(4)+format(4):
        // reserved(6) + data_reference_index(2) + reserved(8)
        // + channelcount(2) + samplesize(2) + pre_defined(2) + reserved(2) + samplerate(4, 16.16 fixed)
        int baseOffset = entryOffset + 8;
        int channelOffset = baseOffset + 6 + 2 + 8;
        int sampleSizeOffset = channelOffset + 2;
        int sampleRateOffset = sampleSizeOffset + 2 + 2 + 2;

        if (sampleRateOffset + 4 <= payload.Length)
        {
            track.Channels = ReadU16BE(payload, channelOffset);
            track.BitsPerSample = ReadU16BE(payload, sampleSizeOffset);
            uint sampleRateFixed = ReadU32BE(payload, sampleRateOffset);
            track.SampleRate = sampleRateFixed >> 16;
        }
    }

    private static void ExtractDecoderConfig(byte[] payload, int entryOffset, int entrySize, Mp4TrackInfo track)
    {
        int searchEnd = Math.Min(payload.Length, entryOffset + entrySize);

        // Child boxes (avcC/hvcC/esds) are nested *after* the sample entry's own fixed-size
        // fields, not immediately after its 8-byte size+format header. Skipping straight to
        // entryOffset+8 (as if children started there) reads into those fixed fields - which
        // are reserved/zeroed - so the "box size" comes back 0 and the scan bails out before
        // finding anything. VisualSampleEntry and AudioSampleEntry each have a different fixed
        // field width, so compute the correct child-box start per track type.
        //
        // AudioSampleEntry fixed fields (after size+format): reserved(6) + data_reference_index(2)
        // + reserved(8) + channelcount(2) + samplesize(2) + pre_defined(2) + reserved(2) + samplerate(4) = 28 bytes.
        //
        // VisualSampleEntry fixed fields (after size+format): reserved(16) + width(2) + height(2)
        // + horizresolution(4) + vertresolution(4) + reserved(4) + frame_count(2) + compressorname(32)
        // + depth(2) + pre_defined(2) = 70 bytes.
        int fixedFieldsLength = track.TrackType switch
        {
            Mp4TrackType.Audio => 28,
            Mp4TrackType.Video => 70,
            _ => 0
        };

        int pos = entryOffset + 8 + fixedFieldsLength;
        while (pos + 8 <= searchEnd)
        {
            uint innerSize = ReadU32BE(payload, pos);
            if (innerSize < 8 || pos + innerSize > searchEnd)
                break;

            string innerType = Encoding.ASCII.GetString(payload, pos + 4, 4);
            if (innerType is "avcC" or "hvcC" or "esds")
            {
                int dataLen = (int)innerSize - 8;
                if (dataLen > 0 && pos + 8 + dataLen <= payload.Length)
                {
                    byte[] config = new byte[dataLen];
                    Array.Copy(payload, pos + 8, config, 0, dataLen);
                    track.DecoderConfigData = innerType == "esds"
                        ? ExtractAudioSpecificConfigFromEsds(config)
                        : config;
                }
                break;
            }

            pos += (int)innerSize;
        }
    }

    /// <summary>
    /// The 'esds' box content is an MPEG-4 ES_Descriptor (ISO/IEC 14496-1), not a raw
    /// AudioSpecificConfig: version(1)+flags(3) [box FullBox header], then a chain of nested
    /// descriptors (ES_Descriptor tag 0x03 -&gt; DecoderConfigDescriptor tag 0x04 -&gt;
    /// DecoderSpecificInfo tag 0x05), where tag 0x05's payload is the actual AudioSpecificConfig
    /// bytes our AAC decoder needs. This walks that descriptor chain and extracts tag 0x05's
    /// payload; returns the original bytes unchanged if the expected structure isn't found (so
    /// AudioSpecificConfig.Parse can still fail loudly/safely rather than silently misreading).
    /// </summary>
    private static byte[] ExtractAudioSpecificConfigFromEsds(byte[] esdsPayload)
    {
        const int DecoderSpecificInfoTag = 0x05;

        int pos = 4; // skip FullBox header: version(1) + flags(3)
        while (pos < esdsPayload.Length)
        {
            int tag = esdsPayload[pos];
            pos++;

            if (!TryReadDescriptorLength(esdsPayload, ref pos, out int length))
                break;

            if (tag == DecoderSpecificInfoTag)
            {
                if (pos + length > esdsPayload.Length)
                    break;

                var config = new byte[length];
                Array.Copy(esdsPayload, pos, config, 0, length);
                return config;
            }

            // ES_Descriptor (0x03) and DecoderConfigDescriptor (0x04) contain further nested
            // descriptors/fields rather than being opaque payloads, so descend into them by not
            // skipping their content - just continue scanning from here. Any other/unknown tag
            // is treated as opaque and skipped by its declared length.
            if (tag != 0x03 && tag != 0x04)
            {
                pos += length;
            }
            else if (tag == 0x03)
            {
                pos += 2; // ES_ID
                var flags = esdsPayload[pos];
                pos++;
                if ((flags & 0x80) != 0) pos += 2; // streamDependenceFlag -> dependsOn_ES_ID
                if ((flags & 0x40) != 0) pos += 1 + esdsPayload[pos]; // URL_Flag -> URLlength + URLstring
                if ((flags & 0x20) != 0) pos += 2; // OCRstreamFlag -> OCR_ES_Id
            }
            else // tag == 0x04
            {
                pos += 1 + 1 + 3 + 4 + 4; // objectTypeIndication, streamType/flags, bufferSizeDB, maxBitrate, avgBitrate
            }
        }

        return esdsPayload;
    }

    /// <summary>
    /// Reads an MPEG-4 descriptor's variable-length size field (ISO/IEC 14496-1 section 8.3.3):
    /// up to 4 bytes, each contributing 7 bits, with the high bit of each byte signaling
    /// "more bytes follow".
    /// </summary>
    private static bool TryReadDescriptorLength(byte[] data, ref int pos, out int length)
    {
        length = 0;
        for (var i = 0; i < 4; i++)
        {
            if (pos >= data.Length)
                return false;

            byte b = data[pos];
            pos++;
            length = (length << 7) | (b & 0x7F);
            if ((b & 0x80) == 0)
                return true;
        }

        return true;
    }

    private static List<(uint sampleCount, uint sampleDelta)> ParseStts(Mp4BoxReader reader, BoxHeader box)
    {
        byte[] payload = reader.ReadPayload(box);
        var result = new List<(uint, uint)>();
        if (payload.Length < 8)
            return result;

        uint entryCount = ReadU32BE(payload, 4);
        int offset = 8;
        for (uint i = 0; i < entryCount && offset + 8 <= payload.Length; i++)
        {
            uint sampleCount = ReadU32BE(payload, offset);
            uint sampleDelta = ReadU32BE(payload, offset + 4);
            result.Add((sampleCount, sampleDelta));
            offset += 8;
        }

        return result;
    }

    private static List<(uint sampleCount, int sampleOffset)> ParseCtts(Mp4BoxReader reader, BoxHeader box)
    {
        byte[] payload = reader.ReadPayload(box);
        var result = new List<(uint, int)>();
        if (payload.Length < 8)
            return result;

        uint entryCount = ReadU32BE(payload, 4);
        int offset = 8;
        for (uint i = 0; i < entryCount && offset + 8 <= payload.Length; i++)
        {
            uint sampleCount = ReadU32BE(payload, offset);
            int sampleOffset = unchecked((int)ReadU32BE(payload, offset + 4));
            result.Add((sampleCount, sampleOffset));
            offset += 8;
        }

        return result;
    }

    private static List<(uint firstChunk, uint samplesPerChunk, uint sampleDescIndex)> ParseStsc(Mp4BoxReader reader, BoxHeader box)
    {
        byte[] payload = reader.ReadPayload(box);
        var result = new List<(uint, uint, uint)>();
        if (payload.Length < 8)
            return result;

        uint entryCount = ReadU32BE(payload, 4);
        int offset = 8;
        for (uint i = 0; i < entryCount && offset + 12 <= payload.Length; i++)
        {
            uint firstChunk = ReadU32BE(payload, offset);
            uint samplesPerChunk = ReadU32BE(payload, offset + 4);
            uint sampleDescIndex = ReadU32BE(payload, offset + 8);
            result.Add((firstChunk, samplesPerChunk, sampleDescIndex));
            offset += 12;
        }

        return result;
    }

    private static List<long> ParseStco(Mp4BoxReader reader, BoxHeader box)
    {
        byte[] payload = reader.ReadPayload(box);
        var result = new List<long>();
        if (payload.Length < 8)
            return result;

        uint entryCount = ReadU32BE(payload, 4);
        int offset = 8;
        for (uint i = 0; i < entryCount && offset + 4 <= payload.Length; i++)
        {
            result.Add(ReadU32BE(payload, offset));
            offset += 4;
        }

        return result;
    }

    private static List<long> ParseCo64(Mp4BoxReader reader, BoxHeader box)
    {
        byte[] payload = reader.ReadPayload(box);
        var result = new List<long>();
        if (payload.Length < 8)
            return result;

        uint entryCount = ReadU32BE(payload, 4);
        int offset = 8;
        for (uint i = 0; i < entryCount && offset + 8 <= payload.Length; i++)
        {
            result.Add((long)ReadU64BE(payload, offset));
            offset += 8;
        }

        return result;
    }

    private static List<uint> ParseStsz(Mp4BoxReader reader, BoxHeader box, out uint uniformSampleSize)
    {
        byte[] payload = reader.ReadPayload(box);
        var result = new List<uint>();
        uniformSampleSize = 0;

        if (payload.Length < 12)
            return result;

        uniformSampleSize = ReadU32BE(payload, 4);
        uint sampleCount = ReadU32BE(payload, 8);

        if (uniformSampleSize != 0)
            return result; // All samples share the same size; no per-sample table needed.

        int offset = 12;
        for (uint i = 0; i < sampleCount && offset + 4 <= payload.Length; i++)
        {
            result.Add(ReadU32BE(payload, offset));
            offset += 4;
        }

        return result;
    }

    private static HashSet<uint> ParseStss(Mp4BoxReader reader, BoxHeader box)
    {
        byte[] payload = reader.ReadPayload(box);
        var result = new HashSet<uint>();
        if (payload.Length < 8)
            return result;

        uint entryCount = ReadU32BE(payload, 4);
        int offset = 8;
        for (uint i = 0; i < entryCount && offset + 4 <= payload.Length; i++)
        {
            // stss sample numbers are 1-based.
            result.Add(ReadU32BE(payload, offset) - 1);
            offset += 4;
        }

        return result;
    }

    private static List<Mp4SampleEntry> BuildSampleTable(
        List<(uint sampleCount, uint sampleDelta)> stts,
        List<(uint sampleCount, int sampleOffset)>? ctts,
        List<(uint firstChunk, uint samplesPerChunk, uint sampleDescIndex)> stsc,
        List<long> chunkOffsets,
        List<uint>? sampleSizes,
        uint uniformSampleSize,
        HashSet<uint>? syncSamples)
    {
        var samples = new List<Mp4SampleEntry>();

        // Expand stsc into a per-chunk samples-per-chunk lookup.
        int totalChunks = chunkOffsets.Count;
        var samplesPerChunkByChunk = new uint[totalChunks];
        for (int s = 0; s < stsc.Count; s++)
        {
            uint firstChunk = stsc[s].firstChunk; // 1-based
            uint samplesPerChunk = stsc[s].samplesPerChunk;
            uint nextFirstChunk = (s + 1 < stsc.Count) ? stsc[s + 1].firstChunk : (uint)(totalChunks + 1);

            for (uint c = firstChunk; c < nextFirstChunk && c <= totalChunks; c++)
                samplesPerChunkByChunk[c - 1] = samplesPerChunk;
        }

        // Expand stts into a flat per-sample duration sequence (decode time deltas).
        var durations = new List<uint>();
        foreach (var (sampleCount, sampleDelta) in stts)
            for (uint i = 0; i < sampleCount; i++)
                durations.Add(sampleDelta);

        // Expand ctts into a flat per-sample composition offset sequence, if present.
        List<int>? compositionOffsets = null;
        if (ctts != null)
        {
            compositionOffsets = new List<int>();
            foreach (var (sampleCount, sampleOffset) in ctts)
                for (uint i = 0; i < sampleCount; i++)
                    compositionOffsets.Add(sampleOffset);
        }

        uint globalSampleIndex = 0;
        long decodeTime = 0;

        for (int chunkIndex = 0; chunkIndex < totalChunks; chunkIndex++)
        {
            long chunkOffset = chunkOffsets[chunkIndex];
            uint samplesInChunk = samplesPerChunkByChunk[chunkIndex];
            long runningOffset = chunkOffset;

            for (uint s = 0; s < samplesInChunk; s++)
            {
                uint size = uniformSampleSize != 0
                    ? uniformSampleSize
                    : (sampleSizes != null && globalSampleIndex < sampleSizes.Count ? sampleSizes[(int)globalSampleIndex] : 0);

                uint duration = globalSampleIndex < durations.Count ? durations[(int)globalSampleIndex] : 0;
                int compositionOffset = compositionOffsets != null && globalSampleIndex < compositionOffsets.Count
                    ? compositionOffsets[(int)globalSampleIndex]
                    : 0;

                bool isSync = syncSamples == null || syncSamples.Contains(globalSampleIndex);

                samples.Add(new Mp4SampleEntry
                {
                    SampleIndex = globalSampleIndex,
                    Offset = runningOffset,
                    Size = size,
                    DecodeTime = decodeTime,
                    PresentationTime = decodeTime + compositionOffset,
                    Duration = duration,
                    IsSyncSample = isSync
                });

                runningOffset += size;
                decodeTime += duration;
                globalSampleIndex++;
            }
        }

        return samples;
    }

    private static uint ReadU16BE(byte[] data, int offset) =>
        (uint)((data[offset] << 8) | data[offset + 1]);

    private static uint ReadU32BE(byte[] data, int offset) =>
        (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);

    private static ulong ReadU64BE(byte[] data, int offset)
    {
        ulong value = 0;
        for (int i = 0; i < 8; i++)
            value = (value << 8) | data[offset + i];
        return value;
    }
}
