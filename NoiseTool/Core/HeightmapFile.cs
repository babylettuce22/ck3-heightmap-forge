using System.Drawing;
using System.Drawing.Imaging;

namespace NoiseTesting.Core
{
    /// <summary>
    /// Loads an image off disk as a heightfield in 0..1.
    ///
    /// PNG goes through <see cref="Png16"/> because that is the format an existing CK3
    /// heightmap arrives in and GDI+ would silently drop it to 8 bits. Everything else — BMP,
    /// TIFF, JPEG — goes through GDI+, which is fine precisely because those formats are 8 bit
    /// per channel anyway, so nothing is being given up.
    /// </summary>
    public static class HeightmapFile
    {
        /// <summary>Source detail, for reporting: what was on disk before any resampling.</summary>
        public readonly record struct Info(int Width, int Height, int BitsPerSample, string Reader);

        public static (HeightField Field, Info Detail) Load(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("No file selected.", nameof(path));
            if (!File.Exists(path))
                throw new FileNotFoundException($"Heightmap not found: {path}", path);

            return Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase)
                ? LoadPng(path)
                : LoadViaGdi(path);
        }

        private static (HeightField, Info) LoadPng(string path)
        {
            var img = Png16.ReadGrayscale(path);
            var field = new HeightField(img.Width, img.Height);
            Array.Copy(img.Data, field.Data, field.Data.Length);
            return (field, new Info(img.Width, img.Height, img.BitDepth, "16-bit PNG decoder"));
        }

        private static (HeightField, Info) LoadViaGdi(string path)
        {
            using var bmp = new Bitmap(path);
            int w = bmp.Width, h = bmp.Height;
            var field = new HeightField(w, h);

            var bits = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly,
                                    PixelFormat.Format32bppArgb);
            try
            {
                int stride = bits.Stride;
                nint scan0 = bits.Scan0;

                Parallel.For(0, h, () => new byte[stride], (y, _, row) =>
                {
                    System.Runtime.InteropServices.Marshal.Copy(scan0 + y * stride, row, 0, stride);
                    int dst = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int o = x * 4;                                  // BGRA
                        field.Data[dst + x] =
                            (row[o + 2] * 0.2126f + row[o + 1] * 0.7152f + row[o] * 0.0722f) / 255f;
                    }
                    return row;
                }, _ => { });
            }
            finally
            {
                bmp.UnlockBits(bits);
            }

            return (field, new Info(w, h, 8, "GDI+"));
        }
    }
}
