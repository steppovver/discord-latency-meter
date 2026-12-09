using System.Numerics;

namespace DelayMeasure.Core;

/// <summary>Exact arithmetic for clock geometry and directed conversion at API boundaries.</summary>
internal readonly struct ClockFraction : IComparable<ClockFraction>
{
    private static readonly BigInteger MaxDecimalCoefficient = (BigInteger)decimal.MaxValue;
    private static readonly BigInteger DecimalWordMask = uint.MaxValue;
    private readonly BigInteger numerator;
    private readonly BigInteger denominator;

    internal ClockFraction(BigInteger numerator, BigInteger denominator)
    {
        var divisor = BigInteger.GreatestCommonDivisor(numerator, denominator) * denominator.Sign;
        this.numerator = numerator / divisor;
        this.denominator = denominator / divisor;
    }

    internal int Sign => numerator.Sign;

    internal static ClockFraction FromDecimal(decimal value)
    {
        var bits = decimal.GetBits(value);
        BigInteger coefficient = ((BigInteger)(uint)bits[2] << 64) |
            ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        return new(bits[3] < 0 ? -coefficient : coefficient, BigInteger.Pow(10, (bits[3] >> 16) & 0xFF));
    }

    public static implicit operator ClockFraction(long value) => new(value, BigInteger.One);
    public static implicit operator ClockFraction(BigInteger value) => new(value, BigInteger.One);

    public static ClockFraction operator +(ClockFraction a, ClockFraction b) =>
        new(a.numerator * b.denominator + b.numerator * a.denominator, a.denominator * b.denominator);

    public static ClockFraction operator -(ClockFraction a, ClockFraction b) =>
        new(a.numerator * b.denominator - b.numerator * a.denominator, a.denominator * b.denominator);

    public static ClockFraction operator *(ClockFraction a, ClockFraction b) =>
        new(a.numerator * b.numerator, a.denominator * b.denominator);

    public static ClockFraction operator /(ClockFraction a, ClockFraction b) =>
        new(a.numerator * b.denominator, a.denominator * b.numerator);

    public int CompareTo(ClockFraction other) =>
        (numerator * other.denominator).CompareTo(other.numerator * denominator);

    internal ClockFraction Clamp(ClockFraction lower, ClockFraction upper)
    {
        if (CompareTo(lower) < 0)
            return lower;
        return CompareTo(upper) > 0 ? upper : this;
    }

    internal BigInteger Round(int direction) => Round(numerator, direction);

    private BigInteger Round(BigInteger dividend, int direction)
    {
        BigInteger quotient = BigInteger.DivRem(dividend, denominator, out var remainder);
        if (direction == 0)
            return 2 * BigInteger.Abs(remainder) >= denominator ? quotient + remainder.Sign : quotient;
        return remainder.Sign == direction ? quotient + direction : quotient;
    }

    // Choose the finest decimal scale whose rounded coefficient fits in 96 bits.
    internal decimal ToDecimal(int direction = 0)
    {
        BigInteger scaled = numerator * BigInteger.Pow(10, 28);
        for (byte scale = 28; ; scale--)
        {
            BigInteger signed = Round(scaled, direction);
            BigInteger coefficient = BigInteger.Abs(signed);
            if (coefficient <= MaxDecimalCoefficient)
            {
                return new decimal((int)(uint)(coefficient & DecimalWordMask),
                    (int)(uint)((coefficient >> 32) & DecimalWordMask), (int)(uint)(coefficient >> 64),
                    signed.Sign < 0, scale);
            }
            if (scale == 0)
                throw new OverflowException();
            scaled /= 10;
        }
    }
}
