using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WiredTerm.Effects;

public static class StaticNoise
{
    private static readonly Random Rng = new();

    public static WriteableBitmap CreateFrame(int width, int height)
    {
        var wb = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        RefillFrame(wb);
        return wb;
    }

    public static void RefillFrame(WriteableBitmap wb)
    {
        int width = wb.PixelWidth;
        int height = wb.PixelHeight;
        var pixels = new int[width * height];

        for (int i = 0; i < pixels.Length; i++)
        {
            if (Rng.Next(100) < 20)
            {
                int bright = Rng.Next(60, 220);
                int r = (int)(bright * 0.5);
                int g = (int)(bright * 0.2);
                int b = bright;
                int a = Rng.Next(40, 90);
                pixels[i] = (a << 24) | (r << 16) | (g << 8) | b;
            }
            else
            {
                int v = Rng.Next(0, 8);
                pixels[i] = (12 << 24) | (v << 16) | (v << 8) | v;
            }
        }

        wb.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
    }
}
