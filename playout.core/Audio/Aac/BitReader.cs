using System;

namespace OPOP.Core.Audio.Aac;

/// <summary>
/// MSB-first bit reader over a byte buffer, as required for parsing AAC bitstreams
/// (ISO/IEC 14496-3). Bits are read from the most significant bit of each byte first.
/// </summary>
public sealed class BitReader
{
    private readonly byte[] _data;
    private readonly int _startByteOffset;
    private readonly int _totalBits;
    private int _bitPosition;

    public BitReader(byte[] data, int byteOffset = 0, int? byteLength = null)
    {
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _startByteOffset = byteOffset;
        var length = byteLength ?? (data.Length - byteOffset);
        if (byteOffset < 0 || length < 0 || byteOffset + length > data.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength));
        }

        _totalBits = length * 8;
        _bitPosition = 0;
    }

    /// <summary>Total number of bits available to read.</summary>
    public int BitLength => _totalBits;

    /// <summary>Number of bits consumed so far.</summary>
    public int Position => _bitPosition;

    /// <summary>Number of bits remaining to be read.</summary>
    public int BitsRemaining => _totalBits - _bitPosition;

    public bool HasBits(int count) => BitsRemaining >= count;

    /// <summary>
    /// Reads <paramref name="count"/> bits (0-32) MSB-first and returns them as an unsigned integer.
    /// </summary>
    public uint ReadBits(int count)
    {
        if (count < 0 || count > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        if (count == 0)
        {
            return 0;
        }

        if (BitsRemaining < count)
        {
            throw new InvalidOperationException(
                $"AAC bitstream underrun: requested {count} bits but only {BitsRemaining} remain.");
        }

        uint result = 0;
        var remaining = count;
        while (remaining > 0)
        {
            var byteIndex = _startByteOffset + (_bitPosition >> 3);
            var bitOffsetInByte = _bitPosition & 7;
            var bitsAvailableInByte = 8 - bitOffsetInByte;
            var bitsToTake = Math.Min(bitsAvailableInByte, remaining);

            var currentByte = _data[byteIndex];
            var shift = bitsAvailableInByte - bitsToTake;
            var mask = (1 << bitsToTake) - 1;
            var bits = (currentByte >> shift) & mask;

            result = (result << bitsToTake) | (uint)bits;

            _bitPosition += bitsToTake;
            remaining -= bitsToTake;
        }

        return result;
    }

    /// <summary>Reads a single bit as a boolean (1 = true).</summary>
    public bool ReadBit() => ReadBits(1) != 0;

    /// <summary>Reads bits and interprets the result as a signed two's-complement value.</summary>
    public int ReadSignedBits(int count)
    {
        var value = ReadBits(count);
        var signBit = 1u << (count - 1);
        if ((value & signBit) != 0)
        {
            return (int)(value - (signBit << 1));
        }

        return (int)value;
    }

    /// <summary>Skips the given number of bits without returning a value.</summary>
    public void SkipBits(int count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        if (BitsRemaining < count)
        {
            throw new InvalidOperationException(
                $"AAC bitstream underrun while skipping: requested {count} bits but only {BitsRemaining} remain.");
        }

        _bitPosition += count;
    }

    /// <summary>Advances to the next byte boundary, discarding any partial-byte bits.</summary>
    public void ByteAlign()
    {
        var remainder = _bitPosition & 7;
        if (remainder != 0)
        {
            _bitPosition += 8 - remainder;
        }
    }

    /// <summary>Peeks at upcoming bits without advancing the read position.</summary>
    public uint PeekBits(int count)
    {
        var savedPosition = _bitPosition;
        try
        {
            return ReadBits(count);
        }
        finally
        {
            _bitPosition = savedPosition;
        }
    }
}
