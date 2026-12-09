using System.IO;
using System.Media;

namespace WiredTerm.Audio;

public static class SoundEngine
{
    public static bool Enabled { get; set; } = true;

    public static void PlayStartup()  => Fire(BuildStartup);
    public static void PlayNotify()   => Fire(BuildNotify);
    public static void PlayClick()    => Fire(BuildClick);

    static void Fire(Func<byte[]> builder) => Task.Run(() =>
    {
        if (!Enabled) return;
        try
        {
            using var ms = new MemoryStream(builder());
            using var player = new SoundPlayer(ms);
            player.PlaySync();
        }
        catch { }
    });

    static byte[] BuildWav(short[] samples, int sampleRate = 22050)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        int dataSize = samples.Length * 2;
        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataSize);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);
        foreach (var s in samples) bw.Write(s);
        return ms.ToArray();
    }

    static byte[] BuildNotify()
    {
        int sr = 22050;
        int len = sr / 4;
        var samples = new short[len];
        for (int i = 0; i < len; i++)
        {
            double t = (double)i / sr;
            double freq = i < len / 2 ? 880 : 1100;
            double env = Math.Sin(Math.PI * i / len);
            samples[i] = (short)(env * 7000 * Math.Sin(2 * Math.PI * freq * t));
        }
        return BuildWav(samples, sr);
    }

    static byte[] BuildClick()
    {
        int sr = 22050;
        int len = sr / 20;
        var samples = new short[len];
        var rng = new Random();
        for (int i = 0; i < len; i++)
        {
            double env = Math.Pow(1.0 - (double)i / len, 3);
            samples[i] = (short)(env * 1800 * (rng.NextDouble() * 2 - 1));
        }
        return BuildWav(samples, sr);
    }

    static byte[] BuildStartup()
    {
        int sr = 22050;
        int len = (int)(sr * 2.2);
        var samples = new short[len];
        var rng = new Random(42);
        double[] freqs = [440, 880, 1320, 2200, 3300, 4400];
        for (int i = 0; i < len; i++)
        {
            double t = (double)i / sr;
            double env = t < 0.3 ? t / 0.3 : (t > 1.9 ? (2.2 - t) / 0.3 : 1.0);
            double sig = 0;
            foreach (var f in freqs)
                sig += Math.Sin(2 * Math.PI * f * (1 + 0.08 * Math.Sin(2 * Math.PI * 2.7 * t)) * t);
            sig = sig / freqs.Length * 0.65 + (rng.NextDouble() * 2 - 1) * 0.35;
            samples[i] = (short)(env * 5500 * Math.Clamp(sig, -1.0, 1.0));
        }
        return BuildWav(samples, sr);
    }
}
