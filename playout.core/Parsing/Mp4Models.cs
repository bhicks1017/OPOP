using System;
using System.Collections.Generic;

namespace OPOP.Core.Parsing;

/// <summary>
/// Raw box header as read directly from an MP4/MOV ISO-BMFF-style container.
/// Supports both 32-bit and 64-bit ("largesize") box sizes.
/// </summary>
public readonly struct BoxHeader
{
    /// <summary>Four-character box type code, e.g. "ftyp", "moov", "mdat".</summary>
    public string Type { get; }

    /// <summary>Total size of the box (including header) in bytes.</summary>
    public long Size { get; }

    /// <summary>Absolute file offset where this box's header begins.</summary>
    public long HeaderOffset { get; }

    /// <summary>Absolute file offset where this box's payload (after header) begins.</summary>
    public long PayloadOffset { get; }

    /// <summary>Number of bytes consumed by the header itself (8, 16, or extended for uuid boxes).</summary>
    public int HeaderLength { get; }

    public long PayloadLength => Size - HeaderLength;

    public long EndOffset => HeaderOffset + Size;

    public BoxHeader(string type, long size, long headerOffset, int headerLength)
    {
        Type = type;
        Size = size;
        HeaderOffset = headerOffset;
        HeaderLength = headerLength;
        PayloadOffset = headerOffset + headerLength;
    }
}

/// <summary>
/// Container-level format classification, limited to the formats the in-house parser supports.
/// </summary>
public enum Mp4ContainerFormat
{
    Unknown,
    Mp4,
    Mov
}

/// <summary>
/// Media handler type for a parsed track.
/// </summary>
public enum Mp4TrackType
{
    Unknown,
    Video,
    Audio,
    Subtitle
}

/// <summary>
/// One entry in a track's flattened sample table: a single frame/chunk of elementary stream data.
/// </summary>
public sealed class Mp4SampleEntry
{
    public uint SampleIndex { get; set; }

    /// <summary>Absolute file byte offset where this sample's data begins.</summary>
    public long Offset { get; set; }

    /// <summary>Size of this sample's data in bytes.</summary>
    public uint Size { get; set; }

    /// <summary>Decode timestamp, in the track's timescale units.</summary>
    public long DecodeTime { get; set; }

    /// <summary>Presentation timestamp, in the track's timescale units (decode time + composition offset from ctts).</summary>
    public long PresentationTime { get; set; }

    /// <summary>Duration of this sample, in the track's timescale units.</summary>
    public uint Duration { get; set; }

    /// <summary>True if this sample is a sync sample (keyframe), per the stss box. If the track has no stss box, all samples are sync samples.</summary>
    public bool IsSyncSample { get; set; }
}

/// <summary>
/// Parsed metadata and flattened sample table for a single track (video or audio).
/// </summary>
public sealed class Mp4TrackInfo
{
    public uint TrackId { get; set; }

    public Mp4TrackType TrackType { get; set; } = Mp4TrackType.Unknown;

    /// <summary>Four-character codec code from stsd, e.g. "avc1", "hev1", "mp4a".</summary>
    public string CodecFourCc { get; set; } = string.Empty;

    /// <summary>Track timescale (units per second) as declared in mdhd.</summary>
    public uint TimeScale { get; set; }

    /// <summary>Track duration in the track's own timescale units (from mdhd/tkhd).</summary>
    public long DurationTicks { get; set; }

    public double DurationSeconds => TimeScale > 0 ? (double)DurationTicks / TimeScale : 0;

    // Video-specific
    public uint Width { get; set; }
    public uint Height { get; set; }

    // Audio-specific
    public uint SampleRate { get; set; }
    public uint Channels { get; set; }
    public uint BitsPerSample { get; set; }

    /// <summary>
    /// Raw decoder configuration record extracted from the sample description box
    /// (e.g. avcC for H.264, hvcC for H.265, esds for AAC). Opaque bytes intended
    /// for handoff to an external codec/decoder.
    /// </summary>
    public byte[]? DecoderConfigData { get; set; }

    /// <summary>Flattened, presentation-order-ready sample table for this track.</summary>
    public List<Mp4SampleEntry> Samples { get; set; } = new();
}

/// <summary>
/// Top-level parsed container metadata, including all tracks and their sample tables.
/// </summary>
public sealed class Mp4ContainerInfo
{
    public string FilePath { get; set; } = string.Empty;

    public Mp4ContainerFormat Format { get; set; } = Mp4ContainerFormat.Unknown;

    /// <summary>Major brand string from the ftyp box, e.g. "isom", "mp42", "qt  ".</summary>
    public string MajorBrand { get; set; } = string.Empty;

    /// <summary>Overall movie timescale from mvhd.</summary>
    public uint MovieTimeScale { get; set; }

    /// <summary>Overall movie duration, in movie timescale units, from mvhd.</summary>
    public long MovieDurationTicks { get; set; }

    public double DurationSeconds => MovieTimeScale > 0 ? (double)MovieDurationTicks / MovieTimeScale : 0;

    public List<Mp4TrackInfo> Tracks { get; set; } = new();

    public Mp4TrackInfo? PrimaryVideoTrack => Tracks.Find(t => t.TrackType == Mp4TrackType.Video);

    public Mp4TrackInfo? PrimaryAudioTrack => Tracks.Find(t => t.TrackType == Mp4TrackType.Audio);

    public string? ErrorMessage { get; set; }

    public bool IsValid => ErrorMessage == null && Tracks.Count > 0;
}
