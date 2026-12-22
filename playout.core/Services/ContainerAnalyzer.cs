using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using OPOP.Core.Parsing;

namespace OPOP.Core.Services;

/// <summary>
/// Container format analyzer using the in-house managed MP4/MOV box parser with FFmpeg fallback.
/// Detects file type (MP4, MOV, MKV, MPEG), parses metadata, and selects appropriate decoder pipeline.
/// For MP4/MOV containers, uses the pure-managed <see cref="Mp4BoxParser"/> (no native library or
/// external SDK dependency - safe to distribute); falls back to FFmpeg for other formats or when the
/// managed parser cannot parse a given file (corrupted/unsupported variant).
/// </summary>
public class ContainerAnalyzer
{
    private readonly string _ndiResolution;

    public enum ContainerFormat
    {
        Unknown,
        MP4,
        MOV,
        MKV,
        MPEG,
        MPG,
        AVI,
        WebM,
        Fallback  // Use FFmpeg for formats not natively supported
    }

    public class ContainerMetadata
    {
        public ContainerFormat Format { get; set; }
        public UInt64 DurationMs { get; set; }
        public uint VideoTrackCount { get; set; }
        public uint AudioTrackCount { get; set; }
        public uint Width { get; set; }
        public uint Height { get; set; }
        public uint SampleRate { get; set; }
        public uint Channels { get; set; }
        public string VideoCodec { get; set; } = string.Empty;
        public string AudioCodec { get; set; } = string.Empty;
        public bool ManagedParserUsed { get; set; }  // True if parsed by the managed box parser; false if FFmpeg fallback
        public string? ErrorMessage { get; set; }
    }

    public ContainerAnalyzer(string ndiResolution = "1280x720")
    {
        _ndiResolution = ndiResolution;
    }

    /// <summary>
    /// Detect container format from file header/extension.
    /// </summary>
    public static ContainerFormat DetectFormat(string filePath)
    {
        if (!File.Exists(filePath))
            return ContainerFormat.Unknown;

        string ext = Path.GetExtension(filePath).ToLowerInvariant();

        // Quick detection based on extension
        return ext switch
        {
            ".mp4" => ContainerFormat.MP4,
            ".m4v" => ContainerFormat.MP4,
            ".mov" => ContainerFormat.MOV,
            ".mkv" => ContainerFormat.MKV,
            ".mka" => ContainerFormat.MKV,
            ".webm" => ContainerFormat.WebM,
            ".mpg" => ContainerFormat.MPG,
            ".mpeg" => ContainerFormat.MPEG,
            ".avi" => ContainerFormat.AVI,
            _ => DetectFormatFromHeader(filePath)
        };
    }

    /// <summary>
    /// Detect format by reading file magic bytes.
    /// </summary>
    private static ContainerFormat DetectFormatFromHeader(string filePath)
    {
        try
        {
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 12))
            {
                byte[] header = new byte[12];
                int bytesRead = fs.Read(header, 0, 12);

                if (bytesRead < 4)
                    return ContainerFormat.Unknown;

                // MP4/MOV: typically has "ftyp" or "mdat" in first 8 bytes
                if (bytesRead >= 8)
                {
                    string boxType = Encoding.ASCII.GetString(header, 4, 4).TrimEnd('\0');
                    if (boxType == "ftyp" || boxType == "mdat" || boxType == "moov")
                    {
                        // Check ftyp brand to distinguish MP4 vs MOV
                        if (bytesRead >= 12)
                        {
                            string brand = Encoding.ASCII.GetString(header, 8, 4).TrimEnd('\0');
                            if (brand.Contains("qt"))
                                return ContainerFormat.MOV;
                            return ContainerFormat.MP4;
                        }
                        return ContainerFormat.MP4;
                    }
                }

                // MKV: starts with "1A 45 DF A3"
                if (bytesRead >= 4 && header[0] == 0x1A && header[1] == 0x45 && 
                    header[2] == 0xDF && header[3] == 0xA3)
                    return ContainerFormat.MKV;

                // WebM: MKV variant, check for docType
                if (bytesRead >= 4 && header[0] == 0x1A && header[1] == 0x45)
                {
                    if (bytesRead >= 8)
                    {
                        string potential = Encoding.ASCII.GetString(header, 0, 8);
                        if (potential.Contains("webm"))
                            return ContainerFormat.WebM;
                    }
                }

                // MPEG/MPG: starts with "00 00 01 xx" or "FF (bitstream marker)"
                if (bytesRead >= 4)
                {
                    if ((header[0] == 0x00 && header[1] == 0x00 && header[2] == 0x01) ||
                        (header[0] == 0xFF && (header[1] & 0xE0) == 0xE0))
                        return ContainerFormat.MPEG;

                    if ((header[0] == 0xFF && (header[1] & 0xF0) == 0xF0))
                        return ContainerFormat.MPEG;
                }

                // AVI: "RIFF" followed by "AVI "
                if (bytesRead >= 8 && header[0] == 0x52 && header[1] == 0x49 &&
                    header[2] == 0x46 && header[3] == 0x46)
                {
                    string potentialAVI = Encoding.ASCII.GetString(header, 8, 4).TrimEnd('\0');
                    if (potentialAVI == "AVI ")
                        return ContainerFormat.AVI;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error detecting format from header: {ex.Message}");
        }

        return ContainerFormat.Unknown;
    }

    /// <summary>
    /// Parse container metadata using isobmff (if available) or fallback to FFmpeg hints.
    /// </summary>
    public async Task<ContainerMetadata> AnalyzeAsync(string filePath)
    {
        var metadata = new ContainerMetadata
        {
            Format = DetectFormat(filePath),
            ManagedParserUsed = false
        };

        if (!File.Exists(filePath))
        {
            metadata.ErrorMessage = "File not found";
            return metadata;
        }

        // Try the managed MP4/MOV box parser first for supported formats.
        if (IsSupportedByManagedParser(metadata.Format))
        {
            var managedResult = await TryParseWithManagedParserAsync(filePath);
            if (managedResult != null)
            {
                return managedResult;
            }
        }

        // Fallback to FFmpeg-based metadata detection
        return await GetMetadataFromFFmpegAsync(filePath, metadata.Format);
    }

    /// <summary>
    /// Try parsing with the in-house managed MP4/MOV box parser.
    /// </summary>
    private async Task<ContainerMetadata?> TryParseWithManagedParserAsync(string filePath)
    {
        return await Task.Run(() =>
        {
            try
            {
                var parser = new Mp4BoxParser();
                var container = parser.Parse(filePath);

                if (!container.IsValid)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"Managed MP4/MOV parse failed for {filePath}: {container.ErrorMessage}");
                    return null;  // Fallback to FFmpeg
                }

                var metadata = new ContainerMetadata
                {
                    ManagedParserUsed = true,
                    Format = container.Format == Mp4ContainerFormat.Mov ? ContainerFormat.MOV : ContainerFormat.MP4,
                    DurationMs = (UInt64)Math.Max(0, container.DurationSeconds * 1000.0)
                };

                foreach (var track in container.Tracks)
                {
                    if (track.TrackType == Mp4TrackType.Video)
                    {
                        metadata.VideoTrackCount++;
                        metadata.Width = track.Width;
                        metadata.Height = track.Height;
                        metadata.VideoCodec = track.CodecFourCc;
                    }
                    else if (track.TrackType == Mp4TrackType.Audio)
                    {
                        metadata.AudioTrackCount++;
                        metadata.SampleRate = track.SampleRate;
                        metadata.Channels = track.Channels;
                        metadata.AudioCodec = track.CodecFourCc;
                    }
                }

                System.Diagnostics.Debug.WriteLine(
                    $"Managed parser parsed {filePath}: {metadata.DurationMs}ms, " +
                    $"{metadata.VideoTrackCount} video, {metadata.AudioTrackCount} audio");

                return metadata;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Managed parser error: {ex.Message}");
                return null;  // Trigger FFmpeg fallback
            }
        });
    }

    /// <summary>
    /// Check if format is supported by the managed MP4/MOV box parser.
    /// </summary>
    private static bool IsSupportedByManagedParser(ContainerFormat format)
    {
        return format switch
        {
            ContainerFormat.MP4 => true,
            ContainerFormat.MOV => true,
            _ => false
        };
    }

    /// <summary>
    /// Get metadata from FFmpeg fallback (shell out to ffprobe).
    /// This is a placeholder for the actual FFmpeg integration.
    /// In production, would parse ffprobe JSON output for duration, codec, resolution, etc.
    /// </summary>
    private async Task<ContainerMetadata> GetMetadataFromFFmpegAsync(string filePath, ContainerFormat format)
    {
        return await Task.Run(() =>
        {
            var metadata = new ContainerMetadata
            {
                Format = format,
                ManagedParserUsed = false
            };

            try
            {
                // TODO: Integrate with existing FFmpeg metadata extraction
                // For now, return placeholder with error
                metadata.ErrorMessage = "FFmpeg integration pending";
                System.Diagnostics.Debug.WriteLine($"FFmpeg fallback for {filePath} (format={format})");
                return metadata;
            }
            catch (Exception ex)
            {
                metadata.ErrorMessage = ex.Message;
                return metadata;
            }
        });
    }

    /// <summary>
    /// Log isobmff availability and fallback status for diagnostics.
    /// </summary>
    public string GetDiagnostics()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== ContainerAnalyzer Diagnostics ===");
        sb.AppendLine("Managed MP4/MOV Parser: Available (in-house, no native dependency)");
        sb.AppendLine($"NDI Resolution: {_ndiResolution}");
        sb.AppendLine($"Supported Formats: MP4, MOV (managed parser); MKV, MPEG, MPG, AVI, WebM (FFmpeg fallback)");
        sb.AppendLine($"Fallback Decoder: FFmpeg");
        return sb.ToString();
    }
}
