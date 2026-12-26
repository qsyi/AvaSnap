using System.Windows;
using System.Windows.Media;

namespace AvaSnap.Services;

/// <summary>コード生成デカールの種類。.avasnap に名前で保存されるので改名しないこと。</summary>
public enum DecalShape
{
    Frame,
    HoloHeart, HoloStar, HoloSparkle,
    TornPaper, Rings, // 廃止。名前だけ残し、読み込み時に読み飛ばす(消すとプロジェクトごと開けなくなる)
    Tape,
    HalftoneFade, Sunburst,
    NovelClassic, NovelPop, NovelPlain, SpeechBubble, Choices, TextOnly,
    Heart, Star, Sparkle, Flower, Moon, Circle, Box, Triangle,
}

/// <summary>網点のグラデーション。<paramref name="Angle"/> は消えていく向き(度、上 = 0、時計回り)で、
/// 点の並びも一緒に回る。<paramref name="Width"/> は濃い側の端から点が消えるまでの長さ
/// (箱の端から端までに対する%。100 を超えると反対の端でも消えきらない)。</summary>
public sealed record DecalFade(double Angle = 0, double Width = 100);

/// <summary>1種類ぶんの追加時の既定値と、編集パネルの見せ方。
/// <paramref name="WidthFraction"/>/<paramref name="HeightFraction"/> はキャンバスに対する割合
/// (<paramref name="Square"/> なら短辺に対する割合の正方形)。<paramref name="Amount"/> は
/// 種類ごとに意味が変わる1つのつまみ(%)。
/// <paramref name="Sample"/> があれば文字を入れる種類で、高さと文字の大きさは
/// キャンバスの短辺に対する割合になる。</summary>
public sealed record DecalShapeSpec(
    DecalShape Shape, string Name, string AmountLabel,
    double AmountMin, double AmountMax, double Amount, Color Color,
    double WidthFraction, double HeightFraction, bool Square = false,
    bool BehindAvatar = false, bool StretchEdges = false, bool StaysInCanvas = false,
    bool AlignBottom = false, double Rotation = 0,
    double BottomMargin = 0, DecalText? Sample = null)
{
    public bool HasText => Sample is not null;
    public bool HasName => Sample is { Name.Length: > 0 };
    public bool HasTail => Shape == DecalShape.SpeechBubble;
    public DecalFade? Fade => Shape == DecalShape.HalftoneFade ? new DecalFade() : null;
    public DecalStyle Style => new(Corner: Shape == DecalShape.Box ? 12 : 0);
    /// <summary>端まで描き切る種類。ぼかしても箱の縁が薄くならないようにする。</summary>
    public bool FillsBox => Shape is DecalShape.HalftoneFade or DecalShape.Sunburst or DecalShape.NovelPlain;
}

/// <summary>枠線以外の図形デカールを CPU だけで描く(WPF を使わないのでどのスレッドからでも
/// 呼べる)。寸法は全て短辺に対する比で持ち、乱数は固定なので、プレビュー用の小さい
/// バッファと出力解像度の焼き直しで同じ絵になる。</summary>
public static class DecalShapes
{
    public static readonly IReadOnlyList<DecalShapeSpec> All = new DecalShapeSpec[]
    {
        // 追加メニューの並び(5列)。単色の図形は、線の太さを最大にすると塗りつぶしになる。
        Solid(DecalShape.Heart, "ハート", Color.FromRgb(0xFF, 0x7F, 0xB0), rotation: -10),
        Solid(DecalShape.Star, "星", Color.FromRgb(0xFF, 0xD3, 0x4D), rotation: 8),
        Solid(DecalShape.Sparkle, "きらめき", Colors.White),
        Solid(DecalShape.Flower, "花", Color.FromRgb(0xFF, 0xB3, 0xD1)),
        Solid(DecalShape.Moon, "月", Color.FromRgb(0xFF, 0xE0, 0x8A)),
        Solid(DecalShape.Circle, "丸", Colors.White) with { StretchEdges = true },
        Solid(DecalShape.Box, "四角", Colors.White) with { StretchEdges = true },
        Solid(DecalShape.Triangle, "三角", Color.FromRgb(0x8F, 0xD3, 0xFF)),
        new(DecalShape.Frame, "枠線", "線の太さ", 0.5, 20, 1.5, Colors.White, 0.9, 0.9, BehindAvatar: true, StretchEdges: true, StaysInCanvas: true),
        new(DecalShape.Tape, "マスキングテープ", "柄の太さ", 10, 100, 40, Color.FromRgb(0xF6, 0x9F, 0xC0), 0.3, 0.075, StretchEdges: true, Rotation: -6),
        new(DecalShape.HoloHeart, "ホロのハート", "虹の細かさ", 5, 100, 35, Colors.White, 0.26, 0.26, Square: true, Rotation: -10),
        new(DecalShape.HoloStar, "ホロの星", "虹の細かさ", 5, 100, 35, Colors.White, 0.26, 0.26, Square: true, Rotation: 8),
        new(DecalShape.HoloSparkle, "ホロのきらめき", "虹の細かさ", 5, 100, 35, Colors.White, 0.24, 0.24, Square: true),
        new(DecalShape.HalftoneFade, "網点", "点の大きさ", 0.8, 8, 2.6, Colors.White, 1, 0.5, BehindAvatar: true, StretchEdges: true, AlignBottom: true),
        new(DecalShape.Sunburst, "放射線", "線の太さ", 5, 80, 30, Colors.White, 1, 1, BehindAvatar: true, StretchEdges: true),

        new(DecalShape.NovelClassic, "メッセージ窓", "文字の大きさ", 0.5, 12, 3.9, Color.FromRgb(0x1A, 0x21, 0x40), 0.885, 0.28, StretchEdges: true, AlignBottom: true, BottomMargin: 0.04, Sample: SampleLine),
        new(DecalShape.NovelPop, "ポップな窓", "文字の大きさ", 0.5, 12, 3.9, Color.FromRgb(0xFF, 0x7F, 0xB0), 0.875, 0.29, StretchEdges: true, AlignBottom: true, BottomMargin: 0.04, Sample: SampleLine),
        new(DecalShape.NovelPlain, "枠なし", "文字の大きさ", 0.5, 12, 3.9, Color.FromRgb(0xFF, 0xD6, 0xE4), 1, 0.38, StretchEdges: true, AlignBottom: true, Sample: SampleLine),
        new(DecalShape.SpeechBubble, "吹き出し", "文字の大きさ", 1, 20, 4.1, Colors.White, 0.75, 0.42, Square: true, StretchEdges: true, Sample: new("セリフを入力")),
        new(DecalShape.Choices, "選択肢", "文字の大きさ", 1, 15, 3.5, Color.FromRgb(0xFF, 0x7F, 0xB0), 0.83, 0.176, Square: true, StretchEdges: true, Sample: new("はい\nいいえ")),
        new(DecalShape.TextOnly, "文字だけ", "フチの太さ", 0, 14, 7, Colors.White, 0.4, 0.1, Square: true, Sample: new("文字を入力")),
    };

    private static DecalText SampleLine => new("「ここにセリフを入力」", "なまえ");

    private static DecalShapeSpec Solid(DecalShape shape, string name, Color color, double rotation = 0) =>
        new(shape, name, "線の太さ", 3, 100, 100, color, 0.22, 0.22, Square: true, Rotation: rotation);

    public static DecalShapeSpec Spec(DecalShape shape) => FindSpec(shape)!;

    /// <summary>もう描けない種類なら null。</summary>
    public static DecalShapeSpec? FindSpec(DecalShape shape) => All.FirstOrDefault(s => s.Shape == shape);

    /// <summary>1画素の色(0..1、ストレートアルファ)。</summary>
    private readonly record struct Px(double R, double G, double B, double A);

    /// <summary>枠線(<see cref="ShapeRasterizer.RasterizeFrame"/>)以外を描く。</summary>
    internal static ImageAdjustment.PixelBuffer Render(DecalShape shape, int width, int height, Color color, double amount, DecalFade? fade, DecalStyle style)
    {
        double s = Math.Min(width, height);
        double w = width / s, h = height / s; // 短辺 = 1 の座標
        double aa = 1.0 / s;                  // 1画素の大きさ
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;

        Func<double, double, Px> paint = shape switch
        {
            DecalShape.HoloHeart or DecalShape.HoloStar or DecalShape.HoloSparkle => HoloSticker(shape, w, h, aa, r, g, b, amount / 100, style),
            DecalShape.Tape => Tape(w, h, aa, r, g, b, amount / 100, style.PatternAngle),
            DecalShape.HalftoneFade => HalftoneFade(w, h, aa, r, g, b, amount / 100, fade ?? new DecalFade()),
            DecalShape.Sunburst => Sunburst(w, h, aa, r, g, b, amount / 100, style),
            _ => SolidShape(shape, w, h, aa, r, g, b, amount / 100, style),
        };

        int stride = width * 4;
        var pixels = new byte[stride * height];
        Parallel.For(0, height, y =>
        {
            int i = y * stride;
            for (int x = 0; x < width; x++, i += 4)
            {
                var p = paint((x + 0.5) / s, (y + 0.5) / s);
                if (p.A <= 0) continue;
                pixels[i] = ToByte(p.B);
                pixels[i + 1] = ToByte(p.G);
                pixels[i + 2] = ToByte(p.R);
                pixels[i + 3] = ToByte(p.A);
            }
        });
        return new ImageAdjustment.PixelBuffer(pixels, width, height, stride);
    }

    // ---- ホロシール: 白フチ + 虹色の箔 ----

    private static Func<double, double, Px> HoloSticker(DecalShape shape, double w, double h, double aa, double r, double g, double b, double fine, DecalStyle style)
    {
        // 尖った形は外側へ一定幅ふくらませて角を丸め、白フチが角でも途切れないようにする。
        double rounding = shape == DecalShape.HoloHeart ? 0 : 0.045;
        var Sdf = OutlineDistance(shape, w, h, style);
        double border = style.Border / 100;
        double vivid = Math.Clamp(style.Rainbow, 0, 100) / 50;

        double bands = 0.6 + fine * 5;
        return (x, y) =>
        {
            double inside = Sdf(x, y) + rounding; // 内側が正
            double alpha = Edge(inside, aa);
            if (alpha <= 0) return default;

            double cx = x - w / 2, cy = y - h / 2;
            double foilMask = Edge(inside - border, aa);

            // 虹: 斜めの帯を、ゆるいうねりと形の丸みで曲げる。
            double warp = (Fbm(x * 3.2, y * 3.2, 41, 3) - 0.5) * 0.9;
            double bulge = Smooth(0, 0.22, inside - border);
            double phase = (cx * 0.8 + cy * 1.05) * bands + warp + bulge * 0.35;
            double fr = 0.5 + 0.5 * Math.Cos(Math.Tau * phase);
            double fg = 0.5 + 0.5 * Math.Cos(Math.Tau * (phase + 0.36));
            double fb = 0.5 + 0.5 * Math.Cos(Math.Tau * (phase + 0.67));
            // パステルに寄せる(原色のままだと安い虹に見える)。
            fr = 0.60 + 0.40 * fr; fg = 0.62 + 0.36 * fg; fb = 0.74 + 0.26 * fb;
            fr = 0.80 + (fr - 0.80) * vivid; fg = 0.80 + (fg - 0.80) * vivid; fb = 0.87 + (fb - 0.87) * vivid;

            // 箔の照り: 斜めの明るい筋 + 縁の立ち上がり。
            double sheen = Math.Pow(0.5 + 0.5 * Math.Cos(Math.Tau * ((cx - cy * 0.55) * 1.7 + warp * 0.5 + 0.12)), 16);
            double rim = 1 - Smooth(0, 0.05, inside - border);
            double light = 0.30 * sheen + 0.14 * rim * (0.15 - 0.85 * Math.Clamp((cx + cy) * 6, -1, 1));
            // ラメ: まばらな明るい粒。
            double glitterCell = Hash((int)Math.Floor(x * 150), (int)Math.Floor(y * 150), 77);
            if (glitterCell > 0.985) light += 0.45 * (glitterCell - 0.985) / 0.015;

            fr = Math.Clamp((fr + light) * (0.25 + 0.75 * r), 0, 1);
            fg = Math.Clamp((fg + light) * (0.25 + 0.75 * g), 0, 1);
            fb = Math.Clamp((fb + light) * (0.25 + 0.75 * b), 0, 1);

            const double paper = 0.985;
            return new Px(paper + (fr - paper) * foilMask, paper + (fg - paper) * foilMask, paper + (fb - paper) * foilMask, alpha);
        };
    }

    // ---- 単色の図形: 線の太さ 100% で塗りつぶし、それ未満は輪郭だけ ----

    private static Func<double, double, Px> SolidShape(DecalShape shape, double w, double h, double aa, double r, double g, double b, double line, DecalStyle style)
    {
        double rounding = shape is DecalShape.Star or DecalShape.Sparkle ? 0.045 : shape == DecalShape.Triangle ? 0.06 : 0;
        var outline = shape is DecalShape.Moon or DecalShape.Circle or DecalShape.Box ? null : OutlineDistance(shape, w, h, style);
        double corner = Math.Clamp(style.Corner, 0, 100) / 200;
        var bite = MoonBite(style.Phase);

        double Inside(double x, double y)
        {
            if (outline is not null) return outline(x, y) + rounding;
            double cx = x - w / 2, cy = y - h / 2;
            switch (shape)
            {
                case DecalShape.Moon: // 円から、ずらした円をくり抜く
                    double mx = cx / w, my = cy / h;
                    return Math.Min(0.48 - Math.Sqrt(mx * mx + my * my), Math.Sqrt((mx - bite.X) * (mx - bite.X) + (my - bite.Y) * (my - bite.Y)) - bite.Radius);
                case DecalShape.Circle:
                    return Ellipse(cx, cy, w / 2 - aa, h / 2 - aa);
                default: // 角を丸めた四角
                    double qx = Math.Abs(cx) - (w / 2 - aa) + corner, qy = Math.Abs(cy) - (h / 2 - aa) + corner;
                    double outside = Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0));
                    return corner - outside - Math.Min(Math.Max(qx, qy), 0);
            }
        }

        bool filled = line >= 0.995;
        double thick = 0;
        if (!filled)
        {
            // いちばん奥までの深さを 100% とする。
            double deepest = 0;
            for (int j = 0; j < 80; j++)
                for (int i = 0; i < 80; i++)
                    deepest = Math.Max(deepest, Inside((i + 0.5) / 80 * w, (j + 0.5) / 80 * h));
            thick = Math.Max(deepest * line, aa);
        }
        return (x, y) =>
        {
            double inside = Inside(x, y);
            double cover = Edge(inside, aa);
            if (filled || cover <= 0) return new Px(r, g, b, cover);
            // 丸は内側も楕円にする(近似距離のままだと、横長で太いときに内側がくびれる)。
            double hole = shape == DecalShape.Circle
                ? Ellipse(x - w / 2, y - h / 2, w / 2 - aa - thick, h / 2 - aa - thick)
                : inside - thick;
            cover *= 1 - Edge(hole, aa);
            return new Px(r, g, b, cover);
        };
    }

    /// <summary>月をくり抜く円。0 = 細い三日月、40 = 標準、100 = くり抜かない(満月)。</summary>
    private static (double X, double Y, double Radius) MoonBite(double phase)
    {
        phase = Math.Clamp(phase, 0, 100);
        if (phase < 40)
        {
            double t = phase / 40;
            return (0.063 + (0.20 - 0.063) * t, -0.031 + (-0.10 + 0.031) * t, 0.44 + (0.38 - 0.44) * t);
        }
        double k = 1 + (phase - 40) / 60 * 2.9;
        return (0.20 * k, -0.10 * k, 0.38);
    }

    /// <summary>楕円の縁までのおよその距離(内側が正)。</summary>
    private static double Ellipse(double x, double y, double rx, double ry)
    {
        if (rx <= 0 || ry <= 0) return -1;
        double k = Math.Sqrt(x * x / (rx * rx) + y * y / (ry * ry));
        double slope = Math.Sqrt(x * x / (rx * rx * rx * rx) + y * y / (ry * ry * ry * ry));
        return slope < 1e-9 ? Math.Min(rx, ry) : k * (1 - k) / slope;
    }

    /// <summary>輪郭までの符号付き距離(内側が正、短辺 = 1)を返す関数を作る。</summary>
    private static Func<double, double, double> OutlineDistance(DecalShape shape, double w, double h, DecalStyle style)
    {
        const int grid = 384;
        float[] field = BuildDistanceField(Outline(shape, style), grid);
        double Sdf(double x, double y)
        {
            double fx = Math.Clamp(x / w * grid - 0.5, 0, grid - 1.001), fy = Math.Clamp(y / h * grid - 0.5, 0, grid - 1.001);
            int ix = (int)fx, iy = (int)fy;
            double tx = fx - ix, ty = fy - iy;
            double top = field[iy * grid + ix] + (field[iy * grid + ix + 1] - field[iy * grid + ix]) * tx;
            double bot = field[(iy + 1) * grid + ix] + (field[(iy + 1) * grid + ix + 1] - field[(iy + 1) * grid + ix]) * tx;
            return top + (bot - top) * ty;
        }
        return Sdf;
    }

    /// <summary>図形の輪郭(0..1 の正方形内。シールは白フチを含む外形)。</summary>
    private static Point[] Outline(DecalShape shape, DecalStyle style)
    {
        var pts = new List<Point>();
        int points = (int)Math.Clamp(style.Points, 3, 12);
        double sharp = Math.Clamp(style.Sharpness, 0, 100) / 50; // 1 = 標準
        // 頂点がちょうど標本点に乗る数にする(ずれると先が欠ける)。
        int n = shape is DecalShape.Star or DecalShape.HoloStar or DecalShape.Flower ? 36 * points : 180;
        // 角が奇数だと上に寄って見えるぶんを下げる。
        double drop = points % 2 == 0 ? 0 : (1 - Math.Cos(Math.PI / points)) / (1 - Math.Cos(Math.PI / 5));
        for (int i = 0; i < n; i++)
        {
            double t = Math.Tau * i / n;
            double px, py;
            if (shape is DecalShape.HoloHeart or DecalShape.Heart)
            {
                double st = Math.Sin(t);
                px = 16 * st * st * st / 17.0;
                py = -(13 * Math.Cos(t) - 5 * Math.Cos(2 * t) - 2 * Math.Cos(3 * t) - Math.Cos(4 * t)) / 17.0 - 0.15;
            }
            else if (shape == DecalShape.Flower)
            {
                double petal = 0.56 + 0.44 * Math.Pow(Math.Abs(Math.Cos(points / 2.0 * t)), 0.75);
                px = Math.Sin(t) * petal;
                py = -Math.Cos(t) * petal + 0.05 * drop;
            }
            else if (shape == DecalShape.Triangle)
            {
                double seg = 3.0 * i / n;
                int k = (int)seg;
                (double X, double Y) Corner(int c) => (Math.Sin(Math.Tau * c / 3) * 0.95, -Math.Cos(Math.Tau * c / 3) * 0.95 + 0.22);
                var (ax, ay) = Corner(k);
                var (bx, by) = Corner(k + 1);
                px = ax + (bx - ax) * (seg - k);
                py = ay + (by - ay) * (seg - k);
            }
            else if (shape is DecalShape.HoloStar or DecalShape.Star)
            {
                // 直線の星形。角の丸みは距離場の Rounding で付ける。
                double flat = 0.90 * Math.Cos(Math.PI / points); // これより外は多角形になる
                double inner = sharp <= 1 ? flat + (0.44 - flat) * sharp : 0.44 + (0.14 - 0.44) * (sharp - 1);
                double seg = 2.0 * points * i / n;
                int k = (int)seg;
                (double X, double Y) Corner(int c)
                {
                    double angle = Math.Tau * c / (2 * points), radius = c % 2 == 0 ? 0.90 : inner;
                    return (Math.Sin(angle) * radius, -Math.Cos(angle) * radius + 0.06 * drop);
                }
                var (ax, ay) = Corner(k);
                var (bx, by) = Corner(k + 1);
                px = ax + (bx - ax) * (seg - k);
                py = ay + (by - ay) * (seg - k);
            }
            else
            {
                // 内側へ反った4つ角のきらめき。
                double c = Math.Cos(t), sn = Math.Sin(t);
                double bend = sharp <= 1 ? 2 + 1.4 * sharp : 3.4 + 3.6 * (sharp - 1);
                px = Math.Sign(sn) * Math.Pow(Math.Abs(sn), bend) * 0.90;
                py = -Math.Sign(c) * Math.Pow(Math.Abs(c), bend) * 0.90;
            }
            pts.Add(new Point(0.5 + px * 0.47, 0.5 + py * 0.47));
        }
        return pts.ToArray();
    }

    /// <summary>多角形までの符号付き距離(内側が正)を grid x grid で求める。距離は滑らかなので
    /// 粗く作って補間しても輪郭はくっきり出る。</summary>
    private static float[] BuildDistanceField(Point[] poly, int grid)
    {
        var field = new float[grid * grid];
        Parallel.For(0, grid, gy =>
        {
            double y = (gy + 0.5) / grid;
            for (int gx = 0; gx < grid; gx++)
            {
                double x = (gx + 0.5) / grid, best = double.MaxValue;
                bool inside = false;
                for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
                {
                    double ax = poly[j].X, ay = poly[j].Y, bx = poly[i].X, by = poly[i].Y;
                    double ex = bx - ax, ey = by - ay, qx = x - ax, qy = y - ay;
                    double t = Math.Clamp((qx * ex + qy * ey) / (ex * ex + ey * ey + 1e-12), 0, 1);
                    double dx = qx - ex * t, dy = qy - ey * t;
                    best = Math.Min(best, dx * dx + dy * dy);
                    if (ay > y != by > y && x < ex * (y - ay) / (by - ay) + ax) inside = !inside;
                }
                field[gy * grid + gx] = (float)(inside ? Math.Sqrt(best) : -Math.Sqrt(best));
            }
        });
        return field;
    }

    // ---- マスキングテープ: 半透明 + 斜め縞 + ギザギザに切れた両端 ----

    private static Func<double, double, Px> Tape(double w, double h, double aa, double r, double g, double b, double pattern, double angle)
    {
        const double tooth = 0.13;  // ギザギザの間隔(短辺比)
        const double depth = 0.055; // ギザギザの深さ
        double alongX = Math.Sqrt(2) * Math.Cos(angle * Math.PI / 180), alongY = Math.Sqrt(2) * Math.Sin(angle * Math.PI / 180);
        return (x, y) =>
        {
            double zigL = depth * Math.Abs(((y / tooth) % 1) * 2 - 1);
            double zigR = depth * Math.Abs(((y / tooth + 0.37) % 1) * 2 - 1);
            double d = Math.Min(Math.Min(x - zigL, w - x - zigR), Math.Min(y, h - y) + aa / 2);
            double cover = Edge(d, aa);
            if (cover <= 0) return default;

            double period = 0.12 + pattern * 0.9;
            double v = (x * alongX + y * alongY) / period;
            v -= Math.Floor(v);
            double soft = aa * 1.4 / period;
            double stripe = Smooth(0, soft, v) * (1 - Smooth(0.5, 0.5 + soft, v));

            double fiber = (Noise(x * 9, y * 75, 61) - 0.5) * 0.05 + (Noise(x * 90, y * 90, 62) - 0.5) * 0.035;
            double Mix(double c) => Math.Clamp(c + (1 - c) * 0.62 * stripe + fiber, 0, 1);
            double alpha = 0.80 + 0.08 * stripe + (Fbm(x * 4, y * 4, 63, 2) - 0.5) * 0.10;
            return new Px(Mix(r), Mix(g), Mix(b), cover * Math.Clamp(alpha, 0, 1));
        };
    }

    // ---- 網点: 濃い側の端から、点が小さくなりながら消えていく ----

    private static Func<double, double, Px> HalftoneFade(double w, double h, double aa, double r, double g, double b, double cell, DecalFade fade)
    {
        double c45 = Math.Sqrt(0.5);
        double cos = Math.Cos(fade.Angle * Math.PI / 180), sin = Math.Sin(fade.Angle * Math.PI / 180);
        double length = w * Math.Abs(sin) + h * Math.Abs(cos); // 消えていく向きに測った箱の長さ
        double reach = length * Math.Max(fade.Width, 1) / 100;
        return (px, py) =>
        {
            // 角度ぶん回した座標。y は濃い側の端で length になる。
            double x = (px - w / 2) * cos + (py - h / 2) * sin + w / 2;
            double y = (py - h / 2) * cos - (px - w / 2) * sin + length / 2;
            double best = 0;
            double u = (x * c45 + y * c45) / cell, v = (-x * c45 + y * c45) / cell;
            // 点は隣のマスへはみ出すので周囲も見る。大きさは点の中心の位置で決める(丸を保つ)。
            for (int j = -1; j <= 1; j++)
            for (int i = -1; i <= 1; i++)
            {
                double cu = Math.Floor(u) + 0.5 + i, cv = Math.Floor(v) + 0.5 + j;
                double centerY = (cu + cv) * cell * c45;
                double level = Math.Clamp(1 - (length - centerY) / reach, 0, 1.05);
                double radius = cell * 0.76 * Math.Pow(level, 0.85);
                if (radius < cell * 0.05) continue;
                double dist = Math.Sqrt((u - cu) * (u - cu) + (v - cv) * (v - cv)) * cell;
                best = Math.Max(best, Edge(radius - dist, aa));
            }
            return new Px(r, g, b, best);
        };
    }

    // ---- 放射線: 中央を空けて外へ広がる光芒 ----

    private static Func<double, double, Px> Sunburst(double w, double h, double aa, double r, double g, double b, double duty, DecalStyle style)
    {
        int rays = (int)Math.Clamp(style.Rays, 3, 200);
        double hole = Math.Clamp(style.Hole, 0, 100) * 0.006, uneven = 0.10 * Math.Min(1, style.Hole / 40);
        return (x, y) =>
        {
            double dx = x - w / 2, dy = y - h / 2;
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d < 1e-6) return default;
            double t = (Math.Atan2(dy, dx) / Math.Tau + 1) * rays;
            int k = (int)Math.Floor(t);
            // 1本ごとに太さと内側の始まりをずらす。
            double width = duty * (0.65 + 0.7 * Hash(k % rays, 3, 9));
            double off = Math.Abs(t - k - 0.5) * Math.Tau / rays * d; // 光芒の中心からの距離
            double cover = Edge(Math.Min(width, 0.96) * 0.5 * Math.Tau / rays * d - off, aa);
            double start = hole + uneven * Hash(k % rays, 5, 9);
            return new Px(r, g, b, cover * Smooth(start, start + 0.16, d));
        };
    }

    // ---- 共通の部品 ----

    /// <summary>境界までの距離(内側が正)を、1画素ぶんなめらかな覆い具合にする。</summary>
    private static double Edge(double inside, double aa) => Math.Clamp(inside / aa + 0.5, 0, 1);

    private static double Smooth(double a, double b, double x)
    {
        double t = Math.Clamp((x - a) / (b - a), 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static double Hash(int x, int y, int seed)
    {
        uint n = (uint)x * 374761393u + (uint)y * 668265263u + (uint)seed * 2147483647u;
        n = (n ^ (n >> 13)) * 1274126177u;
        return ((n ^ (n >> 16)) & 0xFFFFFF) / (double)0xFFFFFF;
    }

    private static double Noise(double x, double y, int seed)
    {
        int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
        double tx = x - ix, ty = y - iy;
        tx = tx * tx * (3 - 2 * tx);
        ty = ty * ty * (3 - 2 * ty);
        double a = Hash(ix, iy, seed), b = Hash(ix + 1, iy, seed), c = Hash(ix, iy + 1, seed), d = Hash(ix + 1, iy + 1, seed);
        return a + (b - a) * tx + (c - a) * ty + (a - b - c + d) * tx * ty;
    }

    private static double Fbm(double x, double y, int seed, int octaves)
    {
        double sum = 0, amp = 0.5, total = 0;
        for (int i = 0; i < octaves; i++)
        {
            sum += amp * Noise(x, y, seed + i * 17);
            total += amp;
            amp *= 0.5; x *= 2.03; y *= 2.03;
        }
        return sum / total;
    }

    private static byte ToByte(double v) => (byte)Math.Clamp(v * 255 + 0.5, 0, 255);
}
