using System.Numerics;

namespace MediaSweep;

/// <summary>
/// Pure pixel math shared by photo and video-frame analysis. Input is packed 8-bit RGB
/// at "working" resolution (longest side ~640px), so the numbers are comparable across files.
/// </summary>
public static class ImageMetrics
{
    /// <summary>Tiles per side used for local sharpness / uniformity measurements.</summary>
    private const int Grid = 6;

    /// <summary>Tiles per side for the coarse colour signature used to confirm visual matches.</summary>
    private const int ColorGrid = 4;

    private static readonly double[,] Cos = BuildCosTable();

    public static FrameQuality Analyze(ReadOnlySpan<byte> rgb, int w, int h, out ulong phash, out byte[] colorSig)
    {
        if (w < Grid * 2 || h < Grid * 2)
        {
            throw new InvalidDataException($"Image is too small to analyse ({w}x{h}).");
        }

        if (rgb.Length < w * h * 3)
        {
            throw new InvalidDataException("Pixel buffer is shorter than expected.");
        }

        int n = w * h;
        var gray = new float[n];
        var hist = new int[256];
        const int tiles = Grid * Grid;
        var tSumL = new double[tiles];
        var tSumRg = new double[tiles];
        var tSumYb = new double[tiles];
        var tCount = new int[tiles];
        var cSum = new double[ColorGrid * ColorGrid * 3];
        var cCount = new int[ColorGrid * ColorGrid];
        double sumL = 0, sumL2 = 0;

        for (int y = 0; y < h; y++)
        {
            int ty = y * Grid / h;
            int cy = y * ColorGrid / h;
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                int r = rgb[i * 3], g = rgb[i * 3 + 1], b = rgb[i * 3 + 2];
                float l = 0.299f * r + 0.587f * g + 0.114f * b;
                gray[i] = l;
                hist[Math.Min(255, (int)(l + 0.5f))]++;
                sumL += l;
                sumL2 += l * l;

                int t = ty * Grid + x * Grid / w;
                tSumL[t] += l;
                tSumRg[t] += r - g;
                tSumYb[t] += 0.5 * (r + g) - b;
                tCount[t]++;

                int c = cy * ColorGrid + x * ColorGrid / w;
                cSum[c * 3] += r;
                cSum[c * 3 + 1] += g;
                cSum[c * 3 + 2] += b;
                cCount[c]++;
            }
        }

        // Laplacian (second-derivative) energy per tile: high-frequency detail = in focus.
        // Also collect whole-frame directional energies: motion blur wipes out detail along one direction only.
        var tLapSum = new double[tiles];
        var tLapSq = new double[tiles];
        var tLapN = new int[tiles];
        double qx = 0, qy = 0, q1 = 0, q2 = 0, fine = 0;
        long fineN = 0;
        for (int y = 1; y < h - 1; y++)
        {
            int ty = y * Grid / h;
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                float c2 = 2 * gray[i];
                float dx = gray[i - 1] + gray[i + 1] - c2;
                float dy = gray[i - w] + gray[i + w] - c2;
                float d1 = gray[i - w - 1] + gray[i + w + 1] - c2;
                float d2 = gray[i - w + 1] + gray[i + w - 1] - c2;
                float lap = dx + dy;
                qx += dx * dx;
                qy += dy * dy;
                q1 += d1 * d1;
                q2 += d2 * d2;
                fine += lap * lap;
                fineN++;

                int t = ty * Grid + x * Grid / w;
                tLapSum[t] += lap;
                tLapSq[t] += lap * lap;
                tLapN[t]++;
            }
        }

        var tileVar = new double[tiles];
        var tileEnergy = new double[tiles];
        for (int t = 0; t < tiles; t++)
        {
            if (tLapN[t] == 0) continue;
            double mean = tLapSum[t] / tLapN[t];
            tileVar[t] = Math.Max(0, tLapSq[t] / tLapN[t] - mean * mean);
            tileEnergy[t] = Math.Sqrt(tileVar[t]);
        }

        // Second-sharpest tile: a photo with ANY region in focus (e.g. a face with bokeh) is not "blurry",
        // while a single noisy tile can't fool it.
        var sorted = tileVar.OrderByDescending(v => v).ToArray();
        double sharpness = sorted[1];

        // Diagonal neighbours are √2 apart, which roughly doubles their second-derivative energy on smooth content.
        double[] dirs = [qx, qy, q1 / 2, q2 / 2];
        double motionRatio = dirs.Max() < 1e-6 ? 1 : dirs.Min() / dirs.Max();

        // Fine-vs-coarse edge energy. Blurred edges lose most of their energy at full resolution but keep it at
        // half resolution; crisp edges keep it at both. Independent of contrast and of how much "stuff" is in frame.
        double detail = DetailRatio(gray, w, h, fineN == 0 ? 0 : fine / fineN);

        // How much the tiles differ from each other in brightness/colour ("is there a scene here at all?").
        var tMeanL = new double[tiles];
        var tMeanRg = new double[tiles];
        var tMeanYb = new double[tiles];
        for (int t = 0; t < tiles; t++)
        {
            tMeanL[t] = tSumL[t] / tCount[t];
            tMeanRg[t] = tSumRg[t] / tCount[t];
            tMeanYb[t] = tSumYb[t] / tCount[t];
        }

        double structure = Math.Sqrt(Variance(tMeanL) + Variance(tMeanRg) + Variance(tMeanYb));

        // How much the *texture* differs from tile to tile. Carpet/wall/ceiling: the same everywhere.
        double eMean = tileEnergy.Average();
        double textureCv = eMean < 1e-6 ? 0 : Math.Sqrt(Variance(tileEnergy)) / eMean;

        double meanL = sumL / n;
        double contrast = Math.Sqrt(Math.Max(0, sumL2 / n - meanL * meanL));

        colorSig = new byte[ColorGrid * ColorGrid * 3];
        for (int c = 0; c < ColorGrid * ColorGrid; c++)
        {
            int cnt = Math.Max(1, cCount[c]);
            colorSig[c * 3] = (byte)(cSum[c * 3] / cnt);
            colorSig[c * 3 + 1] = (byte)(cSum[c * 3 + 1] / cnt);
            colorSig[c * 3 + 2] = (byte)(cSum[c * 3 + 2] / cnt);
        }

        phash = PHash(gray, w, h);

        return new FrameQuality
        {
            Sharpness = Math.Round(sharpness, 2),
            MeanLuma = Math.Round(meanL, 2),
            Contrast = Math.Round(contrast, 2),
            P01 = Percentile(hist, n, 0.01),
            P05 = Percentile(hist, n, 0.05),
            P95 = Percentile(hist, n, 0.95),
            P99 = Percentile(hist, n, 0.99),
            Structure = Math.Round(structure, 2),
            TextureCv = Math.Round(textureCv, 3),
            MotionRatio = Math.Round(motionRatio, 3),
            Detail = Math.Round(detail, 3),
        };
    }

    private static double DetailRatio(float[] gray, int w, int h, double fineEnergy)
    {
        int cw = w / 2, ch = h / 2;
        if (cw < 8 || ch < 8) return 0;
        var coarse = new float[cw * ch];
        for (int y = 0; y < ch; y++)
        {
            for (int x = 0; x < cw; x++)
            {
                int i = 2 * y * w + 2 * x;
                coarse[y * cw + x] = (gray[i] + gray[i + 1] + gray[i + w] + gray[i + w + 1]) * 0.25f;
            }
        }

        double acc = 0;
        long n = 0;
        for (int y = 1; y < ch - 1; y++)
        {
            for (int x = 1; x < cw - 1; x++)
            {
                int i = y * cw + x;
                float lap = coarse[i - 1] + coarse[i + 1] + coarse[i - cw] + coarse[i + cw] - 4 * coarse[i];
                acc += lap * lap;
                n++;
            }
        }

        double coarseEnergy = acc / n;
        return coarseEnergy < 0.5 ? 0 : fineEnergy / coarseEnergy;
    }

    /// <summary>
    /// 64-bit DCT perceptual hash. Survives resizing, re-compression and mild edits,
    /// so copies saved by different apps still match.
    /// </summary>
    public static ulong PHash(float[] gray, int w, int h)
    {
        const int S = 32;
        var small = new double[S * S];
        var counts = new int[S * S];
        for (int y = 0; y < h; y++)
        {
            int sy = y * S / h;
            for (int x = 0; x < w; x++)
            {
                int s = sy * S + x * S / w;
                small[s] += gray[y * w + x];
                counts[s]++;
            }
        }

        for (int i = 0; i < small.Length; i++)
        {
            small[i] = counts[i] == 0 ? 0 : small[i] / counts[i];
        }

        // Separable DCT, keeping the 8x8 lowest frequencies after the DC row/column.
        var tmp = new double[S, 9];
        for (int y = 0; y < S; y++)
        {
            for (int u = 1; u <= 8; u++)
            {
                double acc = 0;
                for (int x = 0; x < S; x++) acc += small[y * S + x] * Cos[u, x];
                tmp[y, u] = acc;
            }
        }

        var coef = new double[64];
        for (int v = 1; v <= 8; v++)
        {
            for (int u = 1; u <= 8; u++)
            {
                double acc = 0;
                for (int y = 0; y < S; y++) acc += tmp[y, u] * Cos[v, y];
                coef[(v - 1) * 8 + (u - 1)] = acc;
            }
        }

        var copy = (double[])coef.Clone();
        Array.Sort(copy);
        double median = (copy[31] + copy[32]) / 2;
        ulong hash = 0;
        for (int i = 0; i < 64; i++)
        {
            if (coef[i] > median) hash |= 1UL << i;
        }

        return hash;
    }

    public static int Hamming(ulong a, ulong b) => BitOperations.PopCount(a ^ b);

    /// <summary>Mean absolute difference of the 4x4 colour grids (0-255).</summary>
    public static double ColorDistance(byte[]? a, byte[]? b)
    {
        if (a is null || b is null || a.Length != b.Length) return 0;
        int sum = 0;
        for (int i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return (double)sum / a.Length;
    }

    private static double Variance(double[] values)
    {
        double mean = values.Average();
        double acc = 0;
        foreach (var v in values) acc += (v - mean) * (v - mean);
        return acc / values.Length;
    }

    private static int Percentile(int[] hist, int total, double p)
    {
        long target = (long)Math.Ceiling(total * p);
        long acc = 0;
        for (int i = 0; i < hist.Length; i++)
        {
            acc += hist[i];
            if (acc >= target) return i;
        }

        return 255;
    }

    private static double[,] BuildCosTable()
    {
        var t = new double[9, 32];
        for (int u = 0; u < 9; u++)
        {
            for (int x = 0; x < 32; x++)
            {
                t[u, x] = Math.Cos((2 * x + 1) * u * Math.PI / 64.0);
            }
        }

        return t;
    }
}
