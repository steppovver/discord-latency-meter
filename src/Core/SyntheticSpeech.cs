namespace DelayMeasure.Core;

/// <summary>Deterministic synthetic test fixture with known alignment. Contains no human speech.</summary>
public static class SyntheticSpeech
{
    public const int SourceRate = 44_100;
    public const int ReceiverRate = 48_000;
    public const int ShiftMs = 735;

    public static (float[] Source, float[] Receiver) Create(bool distorted, bool duplicate = false, int receiverSeed = 17)
    {
        var source = new float[SourceRate * 2];
        var receiver = new float[ReceiverRate * 5];
        var tones = Tones(17);
        var receivedTones = Tones(receiverSeed);
        var noise = new Random(33);
        for (int i = 0; i < source.Length; i++)
            source[i] = (float)Signal((double)i / SourceRate, tones, false);
        double state = 0;
        for (int i = 0; i < receiver.Length; i++)
        {
            double t = (double)i / ReceiverRate - ShiftMs / 1000d;
            double clean = Signal(t, receivedTones, distorted);
            if (duplicate)
                clean += Signal(t - 2, receivedTones, distorted);
            if (distorted)
            {
                state += 0.30 * (clean - state);
                clean = Math.Tanh(4 * state) / 4 + 0.003 * (2 * noise.NextDouble() - 1);
            }
            receiver[i] = (float)(0.42 * clean);
        }
        return (source, receiver);
    }

    private static (double Frequency, double Time, double Width, double Amplitude)[] Tones(int seed)
    {
        var random = new Random(seed);
        double[] baseHz = [300, 455, 675, 990, 1500, 2150, 3300, 4750];
        return (from hz in baseHz
                from pulse in Enumerable.Range(0, 5)
                select (hz * (0.95 + 0.1 * random.NextDouble()), 0.23 + pulse * 0.36 + 0.18 * random.NextDouble(),
                    0.045 + 0.075 * random.NextDouble(), 0.018 + 0.025 * random.NextDouble())).ToArray();
    }

    private static double Signal(double time,
        (double Frequency, double Time, double Width, double Amplitude)[] tones, bool distorted)
    {
        if (time is < 0 or >= 2)
            return 0;
        double result = 0;
        foreach (var tone in tones)
        {
            double offset = (time - tone.Time) / tone.Width;
            if (Math.Abs(offset) > 3)
                continue;
            double envelope = Math.Exp(-offset * offset);
            if (distorted)
                envelope *= envelope < 0.10 ? 0.2 : 1;
            double phase = (distorted ? 1.5 : 0) + 2 * Math.PI * tone.Frequency *
                (time + 0.0007 * Math.Sin(37 * time));
            result += tone.Amplitude * envelope * Math.Sin(phase);
        }
        return result;
    }
}
