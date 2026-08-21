using System.Buffers.Binary;
using System.IO.Compression;

namespace NoiseTesting.Core
{
    /// <summary>
    /// Minimal 16-bit greyscale PNG codec.
    ///
    /// System.Drawing can only write 8-bit greyscale, and CK3 requires 16-bit, so heightmap.png
    /// has to be written by hand. Reading has the same problem from the other side: GDI+ will
    /// happily open a 16-bit PNG and hand back 8 bits, which quantises a heightmap to 256 levels
    /// and terraces every slope in it. Importing an existing CK3 heightmap therefore needs a
    /// decoder of our own too.
    /// </summary>
    public static class Png16
    {
        private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

        /// <summary>Decoded image, as greyscale in 0..1 at whatever precision the file held.</summary>
        public readonly record struct Image(int Width, int Height, float[] Data, int BitDepth);

        /// <summary>
        /// Reads a PNG to greyscale, preserving the full sample precision.
        ///
        /// Covers the colour types a heightmap turns up as — greyscale, RGB, palette, and the
        /// alpha variants of each — at every bit depth the format allows. Adam7 interlacing is
        /// the one omission; it is vanishingly rare for this kind of image and supporting it
        /// means a second, quite different reassembly path.
        /// </summary>
        public static Image ReadGrayscale(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);

            Span<byte> sig = stackalloc byte[8];
            if (fs.ReadAtLeast(sig, 8, throwOnEndOfStream: false) < 8 || !sig.SequenceEqual(Signature))
                throw new InvalidDataException($"Not a PNG file: {Path.GetFileName(path)}");

            try
            {
                return ReadChunks(fs);
            }
            catch (EndOfStreamException)
            {
                // Every read past the signature is sized from the file's own headers, so
                // running out of bytes means the file disagrees with itself.
                throw new InvalidDataException(
                    $"PNG file is truncated or corrupt: {Path.GetFileName(path)}");
            }
            catch (InvalidDataException e) when (e.Source == "System.IO.Compression")
            {
                throw new InvalidDataException(
                    $"PNG image data is corrupt: {Path.GetFileName(path)}");
            }
        }

        private static Image ReadChunks(Stream fs)
        {
            int width = 0, height = 0, bitDepth = 0, colourType = 0;
            byte[]? palette = null;
            var idat = new MemoryStream(1 << 20);
            bool haveHeader = false;

            // Outside the loop: a file with many chunks would otherwise grow the stack frame
            // once per chunk, since stackalloc is not released until the method returns.
            var head = new byte[8];

            while (true)
            {
                fs.ReadExactly(head);
                int length = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(0, 4));
                if (length < 0) throw new InvalidDataException("PNG chunk length out of range.");

                string type = System.Text.Encoding.ASCII.GetString(head, 4, 4);

                var data = new byte[length];
                fs.ReadExactly(data);
                fs.Seek(4, SeekOrigin.Current);      // CRC; the file system already checksums

                switch (type)
                {
                    case "IHDR":
                        width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(0));
                        height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(4));
                        bitDepth = data[8];
                        colourType = data[9];
                        if (data[12] != 0)
                            throw new NotSupportedException(
                                "Interlaced PNG is not supported. Re-save the image without Adam7 interlacing.");
                        haveHeader = true;
                        break;

                    case "PLTE":
                        palette = data;
                        break;

                    case "IDAT":
                        idat.Write(data, 0, data.Length);
                        break;

                    case "IEND":
                        goto done;
                }
            }

        done:
            if (!haveHeader) throw new InvalidDataException("PNG has no IHDR chunk.");
            if (width <= 0 || height <= 0) throw new InvalidDataException("PNG has zero dimensions.");

            int channels = colourType switch
            {
                0 => 1,      // greyscale
                2 => 3,      // RGB
                3 => 1,      // palette index
                4 => 2,      // greyscale + alpha
                6 => 4,      // RGBA
                _ => throw new NotSupportedException($"Unknown PNG colour type {colourType}."),
            };

            long rowBits = (long)width * channels * bitDepth;
            int rowBytes = (int)((rowBits + 7) / 8);
            long total = (long)height * (rowBytes + 1);
            if (total > int.MaxValue)
                throw new NotSupportedException("PNG is too large to decode in one buffer.");

            var raw = new byte[total];
            idat.Position = 0;
            using (var z = new ZLibStream(idat, CompressionMode.Decompress))
                z.ReadExactly(raw, 0, raw.Length);

            Unfilter(raw, width, height, rowBytes, Math.Max(channels * bitDepth / 8, 1));

            return new Image(width, height,
                             ToGrayscale(raw, width, height, rowBytes, bitDepth, colourType, channels, palette),
                             bitDepth);
        }

        /// <summary>
        /// Reverses the per-scanline filters in place, leaving the rows still separated by
        /// their filter-type byte. Each row's predictor reads the row above it, so this has to
        /// run top to bottom before anything can be sampled.
        /// </summary>
        private static void Unfilter(byte[] raw, int width, int height, int rowBytes, int bpp)
        {
            for (int y = 0; y < height; y++)
            {
                int row = y * (rowBytes + 1);
                int filter = raw[row];
                int cur = row + 1;
                int up = cur - (rowBytes + 1);

                switch (filter)
                {
                    case 0:
                        break;

                    case 1:
                        for (int i = bpp; i < rowBytes; i++)
                            raw[cur + i] = (byte)(raw[cur + i] + raw[cur + i - bpp]);
                        break;

                    case 2:
                        if (y > 0)
                            for (int i = 0; i < rowBytes; i++)
                                raw[cur + i] = (byte)(raw[cur + i] + raw[up + i]);
                        break;

                    case 3:
                        for (int i = 0; i < rowBytes; i++)
                        {
                            int a = i >= bpp ? raw[cur + i - bpp] : 0;
                            int b = y > 0 ? raw[up + i] : 0;
                            raw[cur + i] = (byte)(raw[cur + i] + ((a + b) >> 1));
                        }
                        break;

                    case 4:
                        for (int i = 0; i < rowBytes; i++)
                        {
                            int a = i >= bpp ? raw[cur + i - bpp] : 0;
                            int b = y > 0 ? raw[up + i] : 0;
                            int c = (y > 0 && i >= bpp) ? raw[up + i - bpp] : 0;
                            raw[cur + i] = (byte)(raw[cur + i] + Paeth(a, b, c));
                        }
                        break;

                    default:
                        throw new InvalidDataException($"Unknown PNG filter type {filter} on row {y}.");
                }
            }
        }

        private static int Paeth(int a, int b, int c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }

        private static float[] ToGrayscale(
            byte[] raw, int width, int height, int rowBytes,
            int bitDepth, int colourType, int channels, byte[]? palette)
        {
            var outp = new float[(long)width * height <= int.MaxValue
                ? width * height
                : throw new NotSupportedException("PNG is too large for a single array.")];

            // Rec. 709 luma. For the usual case of a grey image stored as RGB the three
            // channels are equal and the weights cancel out, but a genuinely coloured source
            // then still lands somewhere sensible instead of taking whatever red happens to be.
            const float Lr = 0.2126f, Lg = 0.7152f, Lb = 0.0722f;

            Parallel.For(0, height, y =>
            {
                int row = y * (rowBytes + 1) + 1;
                int dst = y * width;

                for (int x = 0; x < width; x++)
                {
                    float v;

                    if (colourType == 3)
                    {
                        int index = (int)SampleRaw(raw, row, x, 0, 1, bitDepth);
                        int o = index * 3;
                        v = palette is not null && o + 2 < palette.Length
                            ? (palette[o] * Lr + palette[o + 1] * Lg + palette[o + 2] * Lb) / 255f
                            : 0f;
                    }
                    else
                    {
                        float max = (1 << bitDepth) - 1;
                        if (channels >= 3)
                        {
                            float r = SampleRaw(raw, row, x, 0, channels, bitDepth) / max;
                            float g = SampleRaw(raw, row, x, 1, channels, bitDepth) / max;
                            float b = SampleRaw(raw, row, x, 2, channels, bitDepth) / max;
                            v = r * Lr + g * Lg + b * Lb;
                        }
                        else
                        {
                            v = SampleRaw(raw, row, x, 0, channels, bitDepth) / max;
                        }
                    }

                    outp[dst + x] = v;
                }
            });

            return outp;
        }

        /// <summary>One sample, for any bit depth the format allows.</summary>
        private static uint SampleRaw(byte[] raw, int rowStart, int x, int channel, int channels, int bitDepth)
        {
            switch (bitDepth)
            {
                case 16:
                {
                    int o = rowStart + (x * channels + channel) * 2;
                    return (uint)((raw[o] << 8) | raw[o + 1]);
                }
                case 8:
                    return raw[rowStart + x * channels + channel];
                default:
                {
                    // 1, 2 and 4 bits, packed big-endian within each byte.
                    long bit = (long)(x * channels + channel) * bitDepth;
                    int o = rowStart + (int)(bit >> 3);
                    int shift = 8 - bitDepth - (int)(bit & 7);
                    return (uint)((raw[o] >> shift) & ((1 << bitDepth) - 1));
                }
            }
        }

        public static void WriteGrayscale(string path, int width, int height, ushort[] pixels)
        {
            if (pixels.Length != (long)width * height)
                throw new ArgumentException("Pixel buffer does not match the given dimensions.", nameof(pixels));

            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            fs.Write(Signature);

            // IHDR: bit depth 16, colour type 0 (greyscale), no interlace.
            var ihdr = new byte[13];
            BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), width);
            BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
            ihdr[8] = 16;   // bit depth
            ihdr[9] = 0;    // colour type: greyscale
            ihdr[10] = 0;   // compression: deflate
            ihdr[11] = 0;   // filter method: adaptive
            ihdr[12] = 0;   // interlace: none
            WriteChunk(fs, "IHDR", ihdr);

            WriteChunk(fs, "IDAT", CompressScanlines(width, height, pixels));
            WriteChunk(fs, "IEND", Array.Empty<byte>());
        }

        private static byte[] CompressScanlines(int width, int height, ushort[] pixels)
        {
            int rowBytes = width * 2;
            var raw = new byte[rowBytes];
            var prev = new byte[rowBytes];
            var filtered = new byte[rowBytes];

            using var ms = new MemoryStream(rowBytes * height / 4 + 1024);
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                for (int y = 0; y < height; y++)
                {
                    int src = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        ushort v = pixels[src + x];
                        raw[x * 2] = (byte)(v >> 8);       // PNG is big-endian
                        raw[x * 2 + 1] = (byte)(v & 0xFF);
                    }

                    // "Up" filter: heightmaps are vertically coherent, so this compresses
                    // far better than no filter and is byte-wise trivial for 16-bit samples.
                    for (int i = 0; i < rowBytes; i++)
                        filtered[i] = (byte)(raw[i] - prev[i]);

                    zlib.WriteByte(2); // filter type 2 = Up
                    zlib.Write(filtered, 0, rowBytes);

                    (prev, raw) = (raw, prev);
                }
            }
            return ms.ToArray();
        }

        private static void WriteChunk(Stream s, string type, byte[] data)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
            s.Write(len);

            var typeBytes = new byte[4];
            for (int i = 0; i < 4; i++) typeBytes[i] = (byte)type[i];
            s.Write(typeBytes);
            s.Write(data);

            uint crc = Crc32.Compute(typeBytes, data);
            Span<byte> crcBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
            s.Write(crcBytes);
        }

        private static class Crc32
        {
            private static readonly uint[] Table = BuildTable();

            private static uint[] BuildTable()
            {
                var table = new uint[256];
                for (uint n = 0; n < 256; n++)
                {
                    uint c = n;
                    for (int k = 0; k < 8; k++)
                        c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                    table[n] = c;
                }
                return table;
            }

            public static uint Compute(byte[] a, byte[] b)
            {
                uint c = 0xFFFFFFFFu;
                foreach (byte v in a) c = Table[(c ^ v) & 0xFF] ^ (c >> 8);
                foreach (byte v in b) c = Table[(c ^ v) & 0xFF] ^ (c >> 8);
                return c ^ 0xFFFFFFFFu;
            }
        }
    }
}
