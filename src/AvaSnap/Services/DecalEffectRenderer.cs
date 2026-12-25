using System.Runtime.CompilerServices;
using PixelBuffer = AvaSnap.Services.ImageAdjustment.PixelBuffer;

namespace AvaSnap.Services;

/// <summary>デカール共通の効果(影・ぼかし・フチ・光彩)。元の絵から、重ねて描く画像の列を作る。
/// 寸法は全て元の絵の短辺に対する比なので、どの解像度で描いても同じ見た目になる。</summary>
internal static class DecalEffectRenderer
{
    /// <summary>重ねる1枚。<paramref name="ScaleX"/>/<paramref name="ScaleY"/> は元の絵に対する大きさ、
    /// <paramref name="OffsetX"/>/<paramref name="OffsetY"/> は画面の向きでのずれ(元の絵の幅に対する比)。</summary>
    internal readonly record struct Layer(PixelBuffer Pixels, double ScaleX, double ScaleY, double OffsetX, double OffsetY, double Opacity);

    private sealed class Cached
    {
        public DecalEffects? Effects;
        public Layer[] Layers = [];
    }

    // 元の絵が生きている間だけ、最後に作った効果を覚えておく(位置を動かすだけなら作り直さない)。
    private static readonly ConditionalWeakTable<byte[], Cached> _cache = new();

    /// <param name="solidBacking">フチを裏まで敷くか(画像デカール)。敷かないと半透明の窓の中が白くならない。</param>
    /// <param name="fillsBox">箱の端まで描く種類。ぼかしても端を薄くしない。</param>
    /// <param name="large">写真全体を覆うような種類。短辺が大きいので効果を控えめにする。</param>
    public static Layer[] Layers(PixelBuffer source, DecalEffects effects, bool solidBacking, bool fillsBox, bool large)
    {
        var cached = _cache.GetOrCreateValue(source.Pixels);
        lock (cached)
        {
            if (cached.Effects == effects) return cached.Layers;
            cached.Layers = Build(source, effects, solidBacking, fillsBox, large);
            cached.Effects = effects;
            return cached.Layers;
        }
    }

    private static Layer[] Build(PixelBuffer source, DecalEffects fx, bool solidBacking, bool fillsBox, bool large)
    {
        double unit = Math.Min(source.Width, source.Height) * (large ? 0.3 : 1);
        double shadow = Math.Clamp(fx.Shadow, 0, 100) / 100, glow = Math.Clamp(fx.Glow, 0, 100) / 100;
        double soften = unit * 0.10 * Math.Pow(Math.Clamp(fx.Blur, 0, 100) / 100, 1.5);

        var body = fx.Outline > 0 ? AddOutline(source, unit * 0.10 * Math.Min(fx.Outline, 100) / 100, solidBacking) : source;
        var layers = new List<Layer>();
        Layer Place(PixelBuffer pixels, (double X, double Y) size, double offset = 0, double opacity = 1) =>
            new(pixels, size.X / source.Width, size.Y / source.Height, offset * 0.5 / source.Width, offset * 0.87 / source.Width, opacity);

        if (shadow > 0)
        {
            var (pixels, size) = Blur(body, Hypot(soften, unit * (0.012 + 0.03 * shadow)), fillsBox);
            Recolor(pixels, (_, _, _, a) => (0, 0, 0, a));
            layers.Add(Place(pixels, size, unit * (0.02 + 0.04 * shadow), 0.25 + 0.5 * shadow));
        }
        if (glow > 0)
        {
            var (pixels, size) = Blur(ColorOutline(body, source), Hypot(soften, unit * (0.03 + 0.10 * glow)), fillsBox);
            double gain = 1.4 + 2.2 * glow;
            Recolor(pixels, (b, g, r, a) =>
            {
                // 暗い色は明るく持ち上げて「光」に見せる。
                double max = Math.Max(b, Math.Max(g, r));
                double lift = max < 24 ? 255 - max : 0, k = max < 24 ? 1 : 255 / max;
                return (b * k + lift, g * k + lift, r * k + lift, 255 * (1 - Math.Pow(1 - a / 255, gain)));
            });
            layers.Add(Place(pixels, size, opacity: Math.Pow(glow, 0.6)));
        }
        if (soften > 0)
        {
            var (pixels, size) = Blur(body, soften, fillsBox);
            layers.Add(Place(pixels, size));
        }
        else layers.Add(Place(body, (body.Width, body.Height)));
        return layers.ToArray();
    }

    private static double Hypot(double a, double b) => Math.Sqrt(a * a + b * b);

    private static void Recolor(PixelBuffer buffer, Func<double, double, double, double, (double B, double G, double R, double A)> map)
    {
        var px = buffer.Pixels;
        Parallel.For(0, buffer.Height, y =>
        {
            for (int x = 0, i = y * buffer.Stride; x < buffer.Width; x++, i += 4)
            {
                if (px[i + 3] == 0) continue;
                var (b, g, r, a) = map(px[i], px[i + 1], px[i + 2], px[i + 3]);
                (px[i], px[i + 1], px[i + 2], px[i + 3]) = (ToByte(b), ToByte(g), ToByte(r), ToByte(a));
            }
        });
    }

    /// <summary>まわりに透明な余白を付けたコピー。</summary>
    private static PixelBuffer Pad(PixelBuffer source, int pad)
    {
        int w = source.Width + 2 * pad, h = source.Height + 2 * pad, stride = w * 4;
        var pixels = new byte[stride * h];
        for (int y = 0; y < source.Height; y++)
            Buffer.BlockCopy(source.Pixels, y * source.Stride, pixels, (y + pad) * stride + pad * 4, source.Width * 4);
        return new PixelBuffer(pixels, w, h, stride);
    }

    // ---- ぼかし ----

    /// <summary>ガウスぼかし。大きくぼかすときは縮小してから処理する(結果は滑らかなので差は見えない)。
    /// 返す Size は、結果が元の画素で何画素ぶんの広さにあたるか。</summary>
    private static (PixelBuffer Pixels, (double X, double Y) Size) Blur(PixelBuffer source, double sigma, bool keepEdges)
    {
        var padded = keepEdges ? source : Pad(source, (int)Math.Ceiling(sigma * 3) + 1);
        double shrink = Math.Min(1, 4 / sigma);
        int w = Math.Max(1, (int)Math.Round(padded.Width * shrink)), h = Math.Max(1, (int)Math.Round(padded.Height * shrink));
        var small = ImageAdjustment.ResizeArea(padded, w, h);

        // 透明な画素の色がにじまないよう、アルファを掛けてからぼかす。
        var a = new float[w * h * 4];
        Parallel.For(0, h, y =>
        {
            for (int x = 0, s = y * small.Stride, d = y * w * 4; x < w; x++, s += 4, d += 4)
            {
                float alpha = small.Pixels[s + 3];
                for (int c = 0; c < 3; c++) a[d + c] = small.Pixels[s + c] * alpha;
                a[d + 3] = alpha;
            }
        });
        var t = new float[a.Length];
        float[] kx = Kernel(sigma * w / padded.Width), ky = Kernel(sigma * h / padded.Height);
        Parallel.For(0, h, y => Convolve(a, t, kx, w, y * w * 4, 4));
        Parallel.For(0, w, x => Convolve(t, a, ky, h, x * 4, w * 4));

        var pixels = new byte[w * h * 4];
        Parallel.For(0, h, y =>
        {
            for (int x = 0, i = y * w * 4; x < w; x++, i += 4)
            {
                float alpha = a[i + 3];
                if (alpha < 0.25f) continue;
                for (int c = 0; c < 3; c++) pixels[i + c] = ToByte(a[i + c] / alpha);
                pixels[i + 3] = ToByte(alpha);
            }
        });
        return (new PixelBuffer(pixels, w, h, w * 4), (padded.Width, padded.Height));
    }

    private static float[] Kernel(double sigma)
    {
        int radius = Math.Max(1, (int)Math.Ceiling(sigma * 3));
        var k = new float[2 * radius + 1];
        double sum = 0;
        for (int i = -radius; i <= radius; i++) sum += k[i + radius] = (float)Math.Exp(-i * i / (2 * sigma * sigma + 1e-9));
        for (int i = 0; i < k.Length; i++) k[i] = (float)(k[i] / sum);
        return k;
    }

    /// <summary>1行(または1列)を畳み込む。端の外は端の画素が続くものとする。</summary>
    private static void Convolve(float[] from, float[] to, float[] kernel, int count, int start, int step)
    {
        int radius = kernel.Length / 2;
        for (int i = 0; i < count; i++)
        {
            float b = 0, g = 0, r = 0, a = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int p = start + Math.Clamp(i + k, 0, count - 1) * step;
                float weight = kernel[k + radius];
                b += from[p] * weight; g += from[p + 1] * weight; r += from[p + 2] * weight; a += from[p + 3] * weight;
            }
            int d = start + i * step;
            to[d] = b; to[d + 1] = g; to[d + 2] = r; to[d + 3] = a;
        }
    }

    // ---- フチ ----

    private const double Visible = 0.1; // これより薄い画素は図形の外とみなす

    /// <summary>形に沿った白いフチを付ける(まわりに余白が増える)。</summary>
    private static PixelBuffer AddOutline(PixelBuffer source, double radius, bool solidBacking)
    {
        var body = Pad(source, (int)Math.Ceiling(radius) + 2);
        int w = body.Width, h = body.Height;
        // 距離はなめらかなので、大きい絵では粗く求めて補間しても輪郭はくっきり出る。
        double shrink = Math.Min(1, 1400.0 / Math.Max(w, h));
        int gw = Math.Max(1, (int)Math.Round(w * shrink)), gh = Math.Max(1, (int)Math.Round(h * shrink));
        float[] distance = DistanceToShape(ImageAdjustment.ResizeArea(body, gw, gh));
        double toGridX = (double)gw / w, toGridY = (double)gh / h, unit = 2 / (toGridX + toGridY);

        var pixels = body.Pixels;
        var edge = solidBacking ? null : NearOutside(body);
        Parallel.For(0, h, y =>
        {
            double fy = Math.Clamp((y + 0.5) * toGridY - 0.5, 0, gh - 1);
            int y0 = (int)fy, y1 = Math.Min(y0 + 1, gh - 1);
            double ty = fy - y0;
            for (int x = 0, i = y * body.Stride; x < w; x++, i += 4)
            {
                if (pixels[i + 3] == 255 || edge is not null && !edge[y * w + x]) continue;
                double fx = Math.Clamp((x + 0.5) * toGridX - 0.5, 0, gw - 1);
                int x0 = (int)fx, x1 = Math.Min(x0 + 1, gw - 1);
                double tx = fx - x0;
                double top = distance[y0 * gw + x0] * (1 - tx) + distance[y0 * gw + x1] * tx;
                double bottom = distance[y1 * gw + x0] * (1 - tx) + distance[y1 * gw + x1] * tx;
                double cover = Math.Clamp(radius - (top * (1 - ty) + bottom * ty) * unit + 0.5, 0, 1);
                if (cover <= 0) continue;
                double a = pixels[i + 3] / 255.0, back = (1 - a) * cover, total = a + back;
                for (int c = 0; c < 3; c++) pixels[i + c] = ToByte((pixels[i + c] * a + 255 * back) / total);
                pixels[i + 3] = ToByte(total * 255);
            }
        });
        return body;
    }

    /// <summary>図形の外から2画素以内か(輪郭のなめらかな画素を含む)。半透明の内側と区別する。</summary>
    private static bool[] NearOutside(PixelBuffer buffer)
    {
        int w = buffer.Width, h = buffer.Height;
        const int reach = 2;
        bool[] row = new bool[w * h], near = new bool[w * h];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
                if (buffer.Pixels[y * buffer.Stride + x * 4 + 3] < Visible * 255)
                    for (int k = Math.Max(0, x - reach); k <= Math.Min(w - 1, x + reach); k++) row[y * w + k] = true;
        });
        Parallel.For(0, h, y =>
        {
            for (int k = Math.Max(0, y - reach); k <= Math.Min(h - 1, y + reach); k++)
                for (int x = 0; x < w; x++) near[y * w + x] |= row[k * w + x];
        });
        return near;
    }

    /// <summary>光彩の色がフチの白で薄まらないよう、フチを図形の平均の色で塗ったもの。</summary>
    private static PixelBuffer ColorOutline(PixelBuffer body, PixelBuffer source)
    {
        if (ReferenceEquals(body, source)) return source;
        double b = 0, g = 0, r = 0, sum = 0;
        for (int i = 0; i < source.Pixels.Length; i += 4)
        {
            double a = source.Pixels[i + 3];
            b += source.Pixels[i] * a; g += source.Pixels[i + 1] * a; r += source.Pixels[i + 2] * a;
            sum += a;
        }
        if (sum <= 0) return source;
        var colored = body with { Pixels = (byte[])body.Pixels.Clone() };
        int pad = (body.Width - source.Width) / 2;
        Parallel.For(0, body.Height, y =>
        {
            for (int x = 0, i = y * body.Stride; x < body.Width; x++, i += 4)
            {
                int sx = x - pad, sy = y - pad;
                bool inside = sx >= 0 && sy >= 0 && sx < source.Width && sy < source.Height;
                int s = inside ? sy * source.Stride + sx * 4 : 0;
                if (inside && source.Pixels[s + 3] > 0)
                    (colored.Pixels[i], colored.Pixels[i + 1], colored.Pixels[i + 2]) = (source.Pixels[s], source.Pixels[s + 1], source.Pixels[s + 2]);
                else
                    (colored.Pixels[i], colored.Pixels[i + 1], colored.Pixels[i + 2]) = (ToByte(b / sum), ToByte(g / sum), ToByte(r / sum));
            }
        });
        return colored;
    }

    /// <summary>各画素から図形までの距離(画素単位、内側は0)。輪郭の半端な濃さも位置に反映する。</summary>
    private static float[] DistanceToShape(PixelBuffer buffer)
    {
        int w = buffer.Width, h = buffer.Height;
        const float far = 1e12f;
        var field = new float[w * h];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                double cover = Math.Clamp((buffer.Pixels[y * buffer.Stride + x * 4 + 3] / 255.0 - Visible) / 0.8, 0, 1);
                double gap = Math.Max(0, 0.5 - cover);
                field[y * w + x] = cover <= 0 ? far : (float)(gap * gap);
            }
            Transform(field, y * w, 1, w);
        });
        Parallel.For(0, w, x => Transform(field, x, w, h));
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++) field[y * w + x] = MathF.Sqrt(field[y * w + x]);
        });
        return field;
    }

    /// <summary>1行ぶんの二乗距離変換(Felzenszwalb の放物線の包絡線)。</summary>
    private static void Transform(float[] field, int start, int step, int count)
    {
        var f = new double[count];
        for (int i = 0; i < count; i++) f[i] = field[start + i * step];
        var hull = new int[count];
        var from = new double[count + 1];
        int k = 0;
        from[0] = double.NegativeInfinity;
        from[1] = double.PositiveInfinity;
        for (int q = 1; q < count; q++)
        {
            double cross;
            while (true)
            {
                int p = hull[k];
                cross = (f[q] + (double)q * q - f[p] - (double)p * p) / (2.0 * (q - p));
                if (cross > from[k] || k == 0) break;
                k--;
            }
            if (cross <= from[k]) cross = from[k]; // k == 0 のときだけ起こり得る
            hull[++k] = q;
            from[k] = cross;
            from[k + 1] = double.PositiveInfinity;
        }
        k = 0;
        for (int i = 0; i < count; i++)
        {
            while (from[k + 1] < i) k++;
            double d = i - hull[k];
            field[start + i * step] = (float)(d * d + f[hull[k]]);
        }
    }

    private static byte ToByte(double v) => (byte)Math.Clamp(v + 0.5, 0, 255);
}
