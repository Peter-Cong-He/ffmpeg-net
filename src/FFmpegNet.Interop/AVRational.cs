using System.Globalization;
using System.Runtime.InteropServices;

namespace FFmpegNet.Interop;

/// <summary>
/// FFmpeg's rational number (<c>AVRational</c>): a plain numerator/denominator pair, 8 bytes, alignment 4.
/// </summary>
/// <remarks>
/// FFmpeg uses rationals for time bases, frame rates and sample aspect ratios. A time base is
/// "one tick = num/den seconds"; a frame rate is "den/num seconds per frame". Converting between the two
/// is <c>av_inv_q</c> (swap num and den). Never convert a timestamp to double and back: rounding loses
/// frames on long files, which is why <c>av_rescale_q</c> exists.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public readonly struct AVRational : IEquatable<AVRational>
{
    /// <summary>Numerator.</summary>
    public readonly int num;

    /// <summary>Denominator.</summary>
    public readonly int den;

    /// <summary>Creates a rational.</summary>
    public AVRational(int num, int den)
    {
        this.num = num;
        this.den = den;
    }

    /// <summary>The neutral value 0/1.</summary>
    public static readonly AVRational Zero = new(0, 1);

    /// <summary>1/1.</summary>
    public static readonly AVRational One = new(1, 1);

    /// <summary>1/1000 (milliseconds).</summary>
    public static readonly AVRational Milliseconds = new(1, 1000);

    /// <summary>1/1000000 (microseconds, FFmpeg's default stream time base).</summary>
    public static readonly AVRational Microseconds = new(1, 1_000_000);

    /// <summary>Value as a double (0 when the denominator is 0).</summary>
    public double ToDouble() => den == 0 ? 0d : (double)num / den;

    /// <summary>Converts a double to a rational with the given maximum denominator.</summary>
    public static AVRational FromDouble(double value, int maxDenominator = 1_000_000)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return Zero;
        }

        long bestNum = 1;
        long bestDen = 1;
        double bestError = double.MaxValue;

        // Brute force over denominators is fine here: maxDenominator is small (1e6 at most) and this is
        // only used when configuring encoders, never per frame.
        for (int den = 1; den <= maxDenominator; den++)
        {
            long num = (long)Math.Round(value * den);
            double error = Math.Abs(value - ((double)num / den));
            if (error < bestError)
            {
                bestError = error;
                bestNum = num;
                bestDen = den;
                if (error == 0)
                {
                    break;
                }
            }
        }

        return new AVRational((int)bestNum, (int)bestDen);
    }

    /// <summary>Human readable form, e.g. <c>1/25</c>.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{num}/{den}");

    /// <inheritdoc />
    public bool Equals(AVRational other) => num == other.num && den == other.den;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is AVRational other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(num, den);

    /// <summary>Equality operator.</summary>
    public static bool operator ==(AVRational left, AVRational right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(AVRational left, AVRational right) => !left.Equals(right);
}
