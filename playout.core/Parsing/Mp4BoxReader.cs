using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace OPOP.Core.Parsing;

/// <summary>
/// Low-level reader for ISO-BMFF-style box trees (used by both MP4 and MOV containers).
/// Pure managed implementation - no native library or external dependency.
/// Handles 32-bit box sizes, 64-bit "largesize" boxes (size == 1), and the
/// size == 0 convention (box extends to end of file).
/// </summary>
public sealed class Mp4BoxReader : IDisposable
{
    private readonly FileStream _stream;
    private readonly BinaryReader _reader;
    private bool _disposed;

    /// <summary>Box types that contain nested child boxes rather than opaque payload data.</summary>
    private static readonly HashSet<string> ContainerBoxTypes = new(StringComparer.Ordinal)
    {
        "moov", "trak", "mdia", "minf", "stbl", "edts", "udta", "mvex", "moof", "traf", "mfra", "dinf"
    };

    public Mp4BoxReader(string filePath)
    {
        _stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 64 * 1024);
        _reader = new BinaryReader(_stream);
    }

    public long Length => _stream.Length;

    public bool IsContainerBox(string type) => ContainerBoxTypes.Contains(type);

    /// <summary>
    /// Reads a single box header at the given absolute file offset. Does not move past the payload.
    /// Returns null if there are not enough bytes remaining to form a valid header.
    /// </summary>
    public BoxHeader? ReadBoxHeader(long offset)
    {
        if (offset < 0 || offset + 8 > _stream.Length)
            return null;

        _stream.Seek(offset, SeekOrigin.Begin);

        uint size32 = ReadUInt32BE();
        string type = ReadFourCc();

        long size = size32;
        int headerLength = 8;

        if (size32 == 1)
        {
            // 64-bit "largesize" follows immediately after the type field.
            if (offset + 16 > _stream.Length)
                return null;

            ulong largeSize = ReadUInt64BE();
            size = (long)largeSize;
            headerLength = 16;
        }
        else if (size32 == 0)
        {
            // Box extends to the end of the file (common for a trailing mdat).
            size = _stream.Length - offset;
        }

        if (size < headerLength)
            return null;

        return new BoxHeader(type, size, offset, headerLength);
    }

    /// <summary>
    /// Enumerates immediate child boxes within the given byte range (e.g. the payload of a container box,
    /// or the whole file for top-level boxes).
    /// </summary>
    public IEnumerable<BoxHeader> EnumerateBoxes(long rangeStart, long rangeEnd)
    {
        long offset = rangeStart;
        while (offset < rangeEnd)
        {
            var header = ReadBoxHeader(offset);
            if (header == null)
                yield break;

            var box = header.Value;

            // Guard against malformed/zero-progress boxes causing an infinite loop.
            if (box.Size <= 0 || box.EndOffset > rangeEnd || box.EndOffset <= box.HeaderOffset)
                yield break;

            yield return box;

            offset = box.EndOffset;
        }
    }

    /// <summary>Enumerates the top-level boxes of the entire file.</summary>
    public IEnumerable<BoxHeader> EnumerateTopLevelBoxes() => EnumerateBoxes(0, _stream.Length);

    /// <summary>Enumerates the immediate children of a container box.</summary>
    public IEnumerable<BoxHeader> EnumerateChildren(BoxHeader parent) =>
        EnumerateBoxes(parent.PayloadOffset, parent.EndOffset);

    /// <summary>Reads the full payload of a box into a byte array. Intended for small metadata boxes, not mdat.</summary>
    public byte[] ReadPayload(BoxHeader box)
    {
        if (box.PayloadLength <= 0)
            return Array.Empty<byte>();

        if (box.PayloadLength > int.MaxValue)
            throw new InvalidOperationException($"Box '{box.Type}' payload too large to read into memory ({box.PayloadLength} bytes).");

        _stream.Seek(box.PayloadOffset, SeekOrigin.Begin);
        byte[] buffer = new byte[box.PayloadLength];
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = _stream.Read(buffer, totalRead, buffer.Length - totalRead);
            if (read <= 0)
                break;
            totalRead += read;
        }

        return buffer;
    }

    /// <summary>Reads raw sample data for a given absolute offset/size (used for mdat sample extraction).</summary>
    public byte[] ReadSampleData(long offset, uint size)
    {
        if (offset < 0 || offset + size > _stream.Length)
            throw new InvalidOperationException($"Sample data range [{offset}, {offset + size}) is outside the file bounds.");

        _stream.Seek(offset, SeekOrigin.Begin);
        byte[] buffer = new byte[size];
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = _stream.Read(buffer, totalRead, buffer.Length - totalRead);
            if (read <= 0)
                break;
            totalRead += read;
        }

        return buffer;
    }

    private uint ReadUInt32BE()
    {
        Span<byte> bytes = stackalloc byte[4];
        if (_stream.Read(bytes) != 4)
            throw new EndOfStreamException();
        return (uint)((bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3]);
    }

    private ulong ReadUInt64BE()
    {
        Span<byte> bytes = stackalloc byte[8];
        if (_stream.Read(bytes) != 8)
            throw new EndOfStreamException();
        ulong value = 0;
        for (int i = 0; i < 8; i++)
            value = (value << 8) | bytes[i];
        return value;
    }

    private string ReadFourCc()
    {
        Span<byte> bytes = stackalloc byte[4];
        if (_stream.Read(bytes) != 4)
            throw new EndOfStreamException();
        return Encoding.ASCII.GetString(bytes);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _reader.Dispose();
        _stream.Dispose();
    }
}
