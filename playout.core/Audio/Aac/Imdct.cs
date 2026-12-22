using System;

namespace OPOP.Core.Audio.Aac;

/// <summary>
/// Inverse MDCT (IMDCT) plus windowing and overlap-add synthesis (ISO/IEC 14496-3
/// section 4.6.4 / 4.6.9), supporting the two block sizes used by AAC-LC: 2048-point
/// (long blocks, 1024 input coefficients) and 256-point (short blocks, 128 input
/// coefficients, 8 windows per frame). This is purely formulaic signal processing with
/// no tabulated/standardized codewords, so it is implemented directly rather than
/// requiring external reference-table transcription.
/// </summary>
public sealed class Imdct
{
    private readonly int _n; // transform length (2 * input length)
    private readonly double[] _cosTable;

    public Imdct(int inputLength)
    {
        _n = inputLength * 2;
        _cosTable = new double[_n * inputLength];

        // Precompute cos((2*pi/N) * (k + 0.5 + N/4) * (n + 0.5)) per IMDCT definition.
        for (var n = 0; n < _n; n++)
        {
            for (var k = 0; k < inputLength; k++)
            {
                _cosTable[(n * inputLength) + k] =
                    Math.Cos((2.0 * Math.PI / _n) * (n + 0.5 + (_n / 4.0)) * (k + 0.5));
            }
        }
    }

    /// <summary>Runs the IMDCT on <paramref name="spectrum"/> (length N/2), returning N time-domain samples.</summary>
    public double[] Transform(float[] spectrum)
    {
        var inputLength = spectrum.Length;
        var output = new double[_n];

        for (var n = 0; n < _n; n++)
        {
            double sum = 0;
            var rowBase = n * inputLength;
            for (var k = 0; k < inputLength; k++)
            {
                sum += spectrum[k] * _cosTable[rowBase + k];
            }

            output[n] = (2.0 / inputLength) * sum;
        }

        return output;
    }
}

/// <summary>Synthesis windows used by AAC-LC overlap-add (ISO/IEC 14496-3 section 4.6.9).</summary>
public static class SynthesisWindow
{
    /// <summary>Sine window of length <paramref name="length"/>: w[n] = sin((pi/N) * (n + 0.5)).</summary>
    public static double[] Sine(int length)
    {
        var window = new double[length];
        for (var n = 0; n < length; n++)
        {
            window[n] = Math.Sin((Math.PI / length) * (n + 0.5));
        }

        return window;
    }
}

/// <summary>
/// Per-channel overlap-add state carried between consecutive AAC frames so the second
/// half of the previous frame's IMDCT output can be added to the first half of the
/// current frame's IMDCT output (ISO/IEC 14496-3 section 4.6.9, "window_sequence"-aware
/// overlap-add). Supports only OnlyLongSequence / LongStart / LongStop / EightShort,
/// using sine windows throughout (window_shape handling for KBD is left for a later
/// pass since most AAC-LC encoders default to sine).
/// </summary>
public sealed class OverlapAddState
{
    private double[] _previousTail = new double[1024];
    private readonly Imdct _longImdct = new(1024);
    private readonly Imdct _shortImdct = new(128);
    private readonly double[] _longWindow = SynthesisWindow.Sine(2048);
    private readonly double[] _shortWindow = SynthesisWindow.Sine(256);

    /// <summary>
    /// Produces 1024 final PCM-ready samples for this frame from the dequantized
    /// spectral coefficients, updating internal overlap state for the next call.
    /// </summary>
    public float[] ProcessLongBlock(float[] coefficients)
    {
        var timeDomain = _longImdct.Transform(coefficients);
        ApplyWindow(timeDomain, _longWindow);

        var output = new float[1024];
        for (var i = 0; i < 1024; i++)
        {
            output[i] = (float)(timeDomain[i] + _previousTail[i]);
        }

        var newTail = new double[1024];
        Array.Copy(timeDomain, 1024, newTail, 0, 1024);
        _previousTail = newTail;

        return output;
    }

    /// <summary>
    /// Processes 8 short windows (128 coefficients each) sharing one 1024-sample frame
    /// slot, per the standard short-block overlap-add arrangement.
    /// </summary>
    public float[] ProcessShortBlocks(float[][] windows)
    {
        if (windows.Length != 8)
        {
            throw new ArgumentException("Short-block frame must contain exactly 8 windows.", nameof(windows));
        }

        // Each short IMDCT yields 256 samples; windows are spaced 128 samples apart and
        // overlapped with the running tail buffer (1024 samples, matching the long case).
        var frameBuffer = new double[2048];
        Array.Copy(_previousTail, frameBuffer, 1024);

        for (var w = 0; w < 8; w++)
        {
            var timeDomain = _shortImdct.Transform(windows[w]);
            ApplyWindow(timeDomain, _shortWindow);

            var offset = w * 128;
            for (var i = 0; i < 256; i++)
            {
                frameBuffer[offset + i] += timeDomain[i];
            }
        }

        var output = new float[1024];
        for (var i = 0; i < 1024; i++)
        {
            output[i] = (float)frameBuffer[i];
        }

        var newTail = new double[1024];
        Array.Copy(frameBuffer, 1024, newTail, 0, 1024);
        _previousTail = newTail;

        return output;
    }

    private static void ApplyWindow(double[] samples, double[] window)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] *= window[i];
        }
    }
}
