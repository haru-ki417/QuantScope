using QuantScope.Core.Imaging;

namespace QuantScope.Core.Processing;

/// <summary>取り出す染色（組み合わせごとに分け方が変わるので、組と一緒に選ぶ）</summary>
public enum StainChannel
{
    /// <summary>H&amp;E のうちヘマトキシリン（核）</summary>
    HematoxylinHE,

    /// <summary>H&amp;E のうちエオシン（細胞質・間質）</summary>
    EosinHE,

    /// <summary>H-DAB（免疫染色）のうちヘマトキシリン（対比染色の核）</summary>
    HematoxylinHDab,

    /// <summary>H-DAB のうち DAB（茶色、抗体が結合した所）</summary>
    Dab,
}

/// <summary>画像から推定した 2 つの染料の色（OD の向き、単位ベクトル）。First はヘマトキシリン、Second はエオシンまたは DAB</summary>
public sealed record StainVectors(double[] First, double[] Second, int UsedPixels)
{
    public string Describe(string secondName) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"ヘマトキシリン ({First[0]:0.00}, {First[1]:0.00}, {First[2]:0.00})・{secondName} ({Second[0]:0.00}, {Second[1]:0.00}, {Second[2]:0.00})");
}

/// <summary>
/// 色の分離（カラーデコンボリューション、Ruifrok と Johnston, 2001）。
/// 明視野の染色画像では、光は染料に吸収され、吸光度（OD = −log₁₀(I / I₀)）は染料の量に比例して足し合わさる。
/// 各染料の色（RGB での吸光度の向き）が分かっていれば、画素の OD を染料ごとの量に分けられる。
/// </summary>
public static class ColorDeconvolution
{
    // Ruifrok と Johnston の論文の値（ImageJ の Colour Deconvolution と同じ）
    private static readonly double[] Hematoxylin = [0.650, 0.704, 0.286];
    private static readonly double[] Eosin = [0.072, 0.990, 0.105];
    private static readonly double[] DabVector = [0.268, 0.570, 0.776];

    /// <summary>出力の値の上限（OD）。これより濃い所は張りつく</summary>
    public const float MaxOpticalDensity = 3f;

    public static string Title(StainChannel s) => s switch
    {
        StainChannel.HematoxylinHE => "ヘマトキシリン（H&E）",
        StainChannel.EosinHE => "エオシン（H&E）",
        StainChannel.HematoxylinHDab => "ヘマトキシリン（H-DAB）",
        _ => "DAB（H-DAB）",
    };

    /// <summary>
    /// 1 つの染料の量（OD）を白黒の画像にする。濃く染まった所ほど大きい値（0〜3）。
    /// </summary>
    public static Raster Amount(Raster color, StainChannel stain, StainVectors? estimated = null)
    {
        ArgumentNullException.ThrowIfNull(color);
        if (!color.IsColor) throw new ArgumentException("色を分けるには、カラーの画像が必要です。", nameof(color));
        var (a, b, index) = stain switch
        {
            StainChannel.HematoxylinHE => (Hematoxylin, Eosin, 0),
            StainChannel.EosinHE => (Hematoxylin, Eosin, 1),
            StainChannel.HematoxylinHDab => (Hematoxylin, DabVector, 0),
            _ => (Hematoxylin, DabVector, 1),
        };
        // 画像から推定した色があれば、標準の値の代わりに使う
        if (estimated is not null) (a, b) = (estimated.First, estimated.Second);
        var inv = Inverse(StainMatrix(a, b));
        // 求める染料の列だけを使う: C_k = Σ_c OD_c · inv[c, k]
        double k0 = inv[0, index], k1 = inv[1, index], k2 = inv[2, index];
        double i0 = color.NominalMax;
        var lut = BuildOdLut(color);
        var src = color.Data;
        var dst = new float[color.PixelCount];
        Parallel.For(0, color.Height, y =>
        {
            int row = y * color.Width;
            for (int x = 0; x < color.Width; x++)
            {
                int i = row + x, j = i * 3;
                double r = Od(src[j], i0, lut), g = Od(src[j + 1], i0, lut), bl = Od(src[j + 2], i0, lut);
                double c = (r * k0) + (g * k1) + (bl * k2);
                dst[i] = (float)Math.Clamp(c, 0, MaxOpticalDensity);
            }
        });
        return new Raster(color.Width, color.Height, 1, dst, 0, MaxOpticalDensity);
    }

    /// <summary>
    /// 画像から 2 つの染料の色を推定する（Macenko ら, 2009）。
    /// ① 画素を OD にし、どの色も十分に吸収している（染まっている）画素だけを使う
    /// ② OD のばらつきが最も大きい 2 方向（共分散行列の固有ベクトル）で平面を作り、各画素をその平面に写す
    /// ③ 平面での角度の両端（外れ値を除くため percentile % と 100 − percentile %）を、2 つの染料の向きとする
    /// 染まった画素が少なすぎる・色が 1 つしかないなど、推定できないときは null。
    /// </summary>
    public static StainVectors? EstimateVectors(Raster color, double odThreshold = 0.15, double percentile = 1.0, int maxSamples = 200_000)
    {
        ArgumentNullException.ThrowIfNull(color);
        if (!color.IsColor) throw new ArgumentException("色を分けるには、カラーの画像が必要です。", nameof(color));
        double i0 = color.NominalMax;
        var lut = BuildOdLut(color);
        var src = color.Data;
        int stride = Math.Max(1, color.PixelCount / maxSamples);
        var ods = new List<(double R, double G, double B)>();
        for (int i = 0; i < color.PixelCount; i += stride)
        {
            int j = i * 3;
            double r = Od(src[j], i0, lut), g = Od(src[j + 1], i0, lut), b = Od(src[j + 2], i0, lut);
            if (r >= odThreshold && g >= odThreshold && b >= odThreshold) ods.Add((r, g, b));
        }
        if (ods.Count < 100) return null;

        // 共分散行列
        double mr = ods.Average(o => o.R), mg = ods.Average(o => o.G), mb = ods.Average(o => o.B);
        var cov = new double[3, 3];
        foreach (var (r, g, b) in ods)
        {
            double[] d = [r - mr, g - mg, b - mb];
            for (int p = 0; p < 3; p++) for (int q = 0; q < 3; q++) cov[p, q] += d[p] * d[q];
        }
        for (int p = 0; p < 3; p++) for (int q = 0; q < 3; q++) cov[p, q] /= ods.Count - 1;
        var (values, vectors) = SymmetricEigen(cov);
        var order = Enumerable.Range(0, 3).OrderByDescending(k => values[k]).ToArray();
        if (values[order[1]] <= 1e-12) return null; // 色が 1 つしかない
        double[] e1 = Column(vectors, order[0]), e2 = Column(vectors, order[1]);
        // OD はすべて正なので、平面の軸も正の向きにそろえる（角度が ±180° をまたがないように）
        if (e1.Sum() < 0) e1 = [-e1[0], -e1[1], -e1[2]];
        if (e2.Sum() < 0) e2 = [-e2[0], -e2[1], -e2[2]];

        var angles = ods.Select(o => Math.Atan2((o.R * e2[0]) + (o.G * e2[1]) + (o.B * e2[2]), (o.R * e1[0]) + (o.G * e1[1]) + (o.B * e1[2])))
            .OrderBy(a => a).ToArray();
        double lo = Percentile(angles, percentile), hi = Percentile(angles, 100 - percentile);
        double[] At(double t) => Normalize([(e1[0] * Math.Cos(t)) + (e2[0] * Math.Sin(t)), (e1[1] * Math.Cos(t)) + (e2[1] * Math.Sin(t)), (e1[2] * Math.Cos(t)) + (e2[2] * Math.Sin(t))]);
        double[] v1 = At(lo), v2 = At(hi);
        if (v1.Any(x => x < -0.05) || v2.Any(x => x < -0.05)) return null; // 吸光度が負の向き: 染料の色として成り立たない
        static double[] Positive(double[] v) => Normalize([Math.Max(v[0], 1e-6), Math.Max(v[1], 1e-6), Math.Max(v[2], 1e-6)]);
        v1 = Positive(v1);
        v2 = Positive(v2);
        // ヘマトキシリンは赤い光をよく吸う（R の OD が大きい）ので、R の成分が大きい方をヘマトキシリンとする
        var (first, second) = v1[0] >= v2[0] ? (v1, v2) : (v2, v1);
        double cos = (first[0] * second[0]) + (first[1] * second[1]) + (first[2] * second[2]);
        if (cos > 0.995) return null; // 2 つがほぼ同じ向き: 分けられない
        return new StainVectors(first, second, ods.Count);
    }

    private static double[] Column(double[,] m, int k) => [m[0, k], m[1, k], m[2, k]];

    private static double Percentile(double[] sorted, double p)
    {
        double pos = (sorted.Length - 1) * Math.Clamp(p, 0, 100) / 100;
        int i = (int)Math.Floor(pos);
        return i + 1 < sorted.Length ? sorted[i] + ((sorted[i + 1] - sorted[i]) * (pos - i)) : sorted[i];
    }

    /// <summary>3×3 の対称行列の固有値と固有ベクトル（ヤコビ法、固有ベクトルは列）</summary>
    internal static (double[] Values, double[,] Vectors) SymmetricEigen(double[,] matrix)
    {
        var a = (double[,])matrix.Clone();
        var v = new double[3, 3] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
        for (int sweep = 0; sweep < 50; sweep++)
        {
            double off = Math.Abs(a[0, 1]) + Math.Abs(a[0, 2]) + Math.Abs(a[1, 2]);
            if (off < 1e-15) break;
            for (int p = 0; p < 2; p++)
            {
                for (int q = p + 1; q < 3; q++)
                {
                    if (Math.Abs(a[p, q]) < 1e-18) continue;
                    double theta = (a[q, q] - a[p, p]) / (2 * a[p, q]);
                    double t = Math.Sign(theta == 0 ? 1 : theta) / (Math.Abs(theta) + Math.Sqrt((theta * theta) + 1));
                    double c = 1 / Math.Sqrt((t * t) + 1), s = t * c;
                    for (int k = 0; k < 3; k++)
                    {
                        double akp = a[k, p], akq = a[k, q];
                        a[k, p] = (c * akp) - (s * akq);
                        a[k, q] = (s * akp) + (c * akq);
                    }
                    for (int k = 0; k < 3; k++)
                    {
                        double apk = a[p, k], aqk = a[q, k];
                        a[p, k] = (c * apk) - (s * aqk);
                        a[q, k] = (s * apk) + (c * aqk);
                    }
                    for (int k = 0; k < 3; k++)
                    {
                        double vkp = v[k, p], vkq = v[k, q];
                        v[k, p] = (c * vkp) - (s * vkq);
                        v[k, q] = (s * vkp) + (c * vkq);
                    }
                }
            }
        }
        return ([a[0, 0], a[1, 1], a[2, 2]], v);
    }

    /// <summary>8bit の画像は 256 通りしかないので、OD を先に表にしておく</summary>
    private static double[]? BuildOdLut(Raster color)
    {
        if (color.NominalMin != 0 || color.NominalMax != 255) return null;
        var lut = new double[256];
        for (int v = 0; v < 256; v++) lut[v] = -Math.Log10(Math.Max(v, 1) / 255.0);
        return lut;
    }

    private static double Od(float v, double i0, double[]? lut)
    {
        if (lut is not null)
        {
            int k = (int)Math.Round(v);
            return lut[Math.Clamp(k, 0, 255)];
        }
        return -Math.Log10(Math.Max(v, 1) / i0);
    }

    /// <summary>2 つの染料の向きと、それに直交する 3 つ目（残り）を、単位ベクトルにして行に並べる</summary>
    internal static double[,] StainMatrix(double[] a, double[] b)
    {
        var u = Normalize(a);
        var v = Normalize(b);
        var w = Normalize([(u[1] * v[2]) - (u[2] * v[1]), (u[2] * v[0]) - (u[0] * v[2]), (u[0] * v[1]) - (u[1] * v[0])]);
        var m = new double[3, 3];
        for (int c = 0; c < 3; c++)
        {
            m[0, c] = u[c];
            m[1, c] = v[c];
            m[2, c] = w[c];
        }
        return m;
    }

    private static double[] Normalize(double[] v)
    {
        double n = Math.Sqrt((v[0] * v[0]) + (v[1] * v[1]) + (v[2] * v[2]));
        return [v[0] / n, v[1] / n, v[2] / n];
    }

    /// <summary>3×3 の逆行列（余因子による）</summary>
    internal static double[,] Inverse(double[,] m)
    {
        double a = m[0, 0], b = m[0, 1], c = m[0, 2];
        double d = m[1, 0], e = m[1, 1], f = m[1, 2];
        double g = m[2, 0], h = m[2, 1], i = m[2, 2];
        double det = (a * ((e * i) - (f * h))) - (b * ((d * i) - (f * g))) + (c * ((d * h) - (e * g)));
        if (Math.Abs(det) < 1e-12) throw new ArgumentException("染料の色が似すぎていて分けられません。");
        var r = new double[3, 3];
        r[0, 0] = ((e * i) - (f * h)) / det;
        r[0, 1] = ((c * h) - (b * i)) / det;
        r[0, 2] = ((b * f) - (c * e)) / det;
        r[1, 0] = ((f * g) - (d * i)) / det;
        r[1, 1] = ((a * i) - (c * g)) / det;
        r[1, 2] = ((c * d) - (a * f)) / det;
        r[2, 0] = ((d * h) - (e * g)) / det;
        r[2, 1] = ((b * g) - (a * h)) / det;
        r[2, 2] = ((a * e) - (b * d)) / det;
        return r;
    }

    /// <summary>染料の量から、その染料だけで染めたときの色（確かめ用。量 c の吸光度を RGB に戻す）</summary>
    public static (byte R, byte G, byte B) StainColor(StainChannel stain, double amount = 1)
    {
        var v = Normalize(stain switch
        {
            StainChannel.EosinHE => Eosin,
            StainChannel.Dab => DabVector,
            _ => Hematoxylin,
        });
        static byte Ch(double od) => (byte)Math.Clamp(Math.Round(255 * Math.Pow(10, -od)), 0, 255);
        return (Ch(v[0] * amount), Ch(v[1] * amount), Ch(v[2] * amount));
    }
}
