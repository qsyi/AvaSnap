using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AvaSnap.Services;

/// <summary>セリフ系デカールの文字まわりの設定(プロジェクトにも保存される)。
/// <paramref name="Font"/> はこのPCに入っているフォント名。空ならアプリ同梱の丸ゴシック。
/// <paramref name="TailAngle"/> は吹き出しのしっぽが外周のどこに付くか(中心から見た角度、
/// 上 = 0、時計回り)、<paramref name="TailWidth"/> は付け根の幅(外周に沿った長さ、
/// 吹き出し本体の短辺に対する%)。</summary>
public sealed record DecalText(string Text, string Name = "", string Font = "", double TailAngle = 240, double TailWidth = 30);

/// <summary>ギャルゲー風のメッセージ窓・吹き出し・選択肢・文字だけを描く。寸法は全て
/// 文字の大きさ(u)に対する比で、u は箱の幅に対する割合で決まるので、どの解像度で焼いても
/// 同じ絵になる。<see cref="RenderTargetBitmap"/> を使うので必ず UI スレッドから呼ぶこと。</summary>
public static class DecalTextRenderer
{
    private static readonly Uri AppUri = new("pack://application:,,,/");
    private const string BundledFont = "./Fonts/#Zen Maru Gothic Medium";
    private static readonly Color Dark = Color.FromRgb(0x2B, 0x2B, 0x33);

    /// <summary>このPCに無いフォントや、そのフォントに無い文字は同梱の丸ゴシックで描く。</summary>
    public static FontFamily ResolveFont(string name) =>
        new(AppUri, string.IsNullOrEmpty(name) ? BundledFont : $"{name.Replace(",", ",,")}, {BundledFont}");

    internal static ImageAdjustment.PixelBuffer Render(DecalShape shape, int width, int height, Color color, double amount, DecalText text)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var p = new Painter(dc, width, height, width * amount / 100.0, color, text);
            switch (shape)
            {
                case DecalShape.NovelClassic: p.Classic(); break;
                case DecalShape.NovelPop: p.Pop(); break;
                case DecalShape.NovelPlain: p.Plain(); break;
                case DecalShape.SpeechBubble: p.Bubble(); break;
                case DecalShape.Choices: p.Choices(); break;
                case DecalShape.TextOnly: p.TextOnly(amount); break;
            }
        }
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return ImageAdjustment.PrepareBuffer(rtb);
    }

    /// <summary>選択肢の各行(空行は無視、最低1つ)。</summary>
    private static string[] ChoiceLines(string text)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        return lines.Length > 0 ? lines : new[] { "" };
    }

    private const double ChoiceGap = 0.26; // ボタンの高さに対する間隔

    /// <summary>中身で箱の大きさが決まる種類の、箱の寸法(比だけに意味がある)。
    /// 中身で変わらない種類なら null。</summary>
    public static Size? NaturalSize(DecalShape shape, DecalText text)
    {
        if (shape == DecalShape.Choices)
        {
            int n = ChoiceLines(text.Text).Length;
            return new Size(1, n + (n - 1) * ChoiceGap); // 高さ = ボタン何個ぶんか
        }
        if (shape != DecalShape.TextOnly) return null;
        var ft = PlainText(text, 100, Brushes.White);
        return new Size(ft.WidthIncludingTrailingWhitespace + 2 * TextPadding * 100, ft.Height + 2 * TextPadding * 100);
    }

    private const double TextPadding = 0.3; // 「文字だけ」の周りの余白(文字の大きさ比)。フチがはみ出さない幅

    private static FormattedText PlainText(DecalText text, double size, Brush brush)
    {
        var ft = Format(text.Text.Length > 0 ? text.Text : " ", ResolveFont(text.Font), size, brush);
        // 中央揃えは幅が決まっていないと効かないので、一度測ってから与える。
        double w = ft.WidthIncludingTrailingWhitespace;
        ft.MaxTextWidth = Math.Max(1, w + 1);
        ft.TextAlignment = TextAlignment.Center;
        ft.LineHeight = size * 1.4;
        return ft;
    }

    private static FormattedText Format(string s, FontFamily font, double size, Brush brush) =>
        new(s, CultureInfo.GetCultureInfo("ja-JP"), FlowDirection.LeftToRight,
            new Typeface(font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), Math.Max(0.5, size), brush, 1.0);

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    private static Color Fade(Color c, double alpha) => Color.FromArgb((byte)Math.Round(alpha * 255), c.R, c.G, c.B);

    private static bool IsLight(Color c) => 0.299 * c.R + 0.587 * c.G + 0.114 * c.B > 165;

    private static SolidColorBrush Solid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Brush Gradient(Color from, Color to, bool vertical, params (Color Color, double At)[] middle)
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = vertical ? new Point(0, 1) : new Point(1, 0) };
        b.GradientStops.Add(new GradientStop(from, 0));
        foreach (var (color, at) in middle) b.GradientStops.Add(new GradientStop(color, at));
        b.GradientStops.Add(new GradientStop(to, 1));
        b.Freeze();
        return b;
    }

    private static Pen Line(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }

    private sealed class Painter(DrawingContext dc, double w, double h, double u, Color color, DecalText text)
    {
        private readonly FontFamily _font = ResolveFont(text.Font);

        /// <summary>線の中心ではなく外縁が rect に収まる角丸の箱。</summary>
        private void Box(Rect rect, double radius, Brush? fill, Brush? border = null, double thickness = 0)
        {
            if (rect.Width <= thickness || rect.Height <= thickness) return;
            rect.Inflate(-thickness / 2, -thickness / 2);
            radius = Math.Max(0, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2));
            dc.DrawRoundedRectangle(fill, border is null ? null : Line(border, thickness), rect, radius, radius);
        }

        /// <summary>area に収まるように(入りきらなければ小さくして)折り返した文字。</summary>
        private FormattedText Fit(string s, double size, Size area, Color ink, TextAlignment align, double lineHeight)
        {
            FormattedText ft;
            do
            {
                ft = Format(s, _font, size, Solid(ink));
                ft.MaxTextWidth = Math.Max(1, area.Width);
                ft.LineHeight = Math.Max(0.5, size * lineHeight);
                ft.TextAlignment = align;
                size *= 0.95;
            } while (ft.Height > area.Height && size > 1);
            return ft;
        }

        /// <summary>1行の文字を area の中央へ(幅に入りきらなければ小さくする)。</summary>
        private void Centered(string s, double size, Rect area, Color ink)
        {
            if (s.Length == 0 || area.Width <= 0) return;
            var ft = Format(s, _font, size, Solid(ink));
            if (ft.Width > area.Width) ft = Format(s, _font, size * area.Width / ft.Width, Solid(ink));
            dc.DrawText(ft, new Point(area.X + (area.Width - ft.Width) / 2, area.Y + (area.Height - ft.Height) / 2));
        }

        private double NameWidth(double size, double padding, double min) =>
            Math.Min(w * 0.8, Math.Max(min, Format(text.Name, _font, size, Brushes.White).Width + 2 * padding));

        private void Body(Rect window, Color ink)
        {
            var area = new Rect(window.X + 1.75 * u, window.Y + 1.15 * u, Math.Max(1, window.Width - 3.5 * u), Math.Max(1, window.Height - 1.7 * u));
            dc.DrawText(Fit(text.Text, u, area.Size, ink, TextAlignment.Left, 1.55), area.TopLeft);
        }

        public void Classic()
        {
            Color ink = IsLight(color) ? Dark : Colors.White, edge = Mix(ink, color, 0.12);
            var window = new Rect(0, 0.8 * u, w, Math.Max(1, h - 0.8 * u));
            Box(window, 0.33 * u, Gradient(Fade(color, 0.65), Fade(Mix(color, Colors.Black, IsLight(color) ? 0.08 : 0.5), 0.9), vertical: true),
                Solid(Fade(edge, 0.75)), 0.05 * u);
            var inner = window;
            if (window.Width > 0.4 * u && window.Height > 0.4 * u)
            {
                inner.Inflate(-0.2 * u, -0.2 * u);
                Box(inner, 0.2 * u, null, Solid(Fade(edge, 0.28)), 0.026 * u);
            }

            if (text.Name.Length > 0)
            {
                var tag = new Rect(1.1 * u, 0, NameWidth(0.8 * u, 0.8 * u, 5.5 * u), 1.52 * u);
                Color tagColor = Mix(color, Colors.White, IsLight(color) ? 0.5 : 0.22);
                Box(tag, 0.24 * u, Gradient(Fade(tagColor, 0.96), Fade(Mix(tagColor, color, 0.6), 0.96), vertical: false), Solid(Fade(edge, 0.88)), 0.05 * u);
                Centered(text.Name, 0.8 * u, tag, ink);
            }
            Body(window, ink);

            // 右下の「次へ」の印
            var mark = Geometry.Parse("M0,0 L1.5,0 L0.75,1 Z").Clone();
            mark.Transform = new MatrixTransform(0.4 * u, 0, 0, 0.4 * u, w - 1.65 * u, h - 1.15 * u);
            dc.DrawGeometry(Solid(ink), null, mark);
        }

        public void Pop()
        {
            Color ink = Mix(Color.FromRgb(0x3A, 0x26, 0x32), color, 0.22);
            var window = new Rect(0, 0.9 * u, w, Math.Max(1, h - 0.9 * u));
            Box(window, 1.1 * u, Solid(Fade(Colors.White, 0.96)), Solid(Mix(color, Colors.White, 0.22)), 0.17 * u);
            if (window.Width > u && window.Height > u)
            {
                var inner = window;
                inner.Inflate(-0.44 * u, -0.44 * u);
                var dots = new Pen(Solid(Mix(color, Colors.White, 0.55)), 0.07 * u) { DashStyle = new DashStyle(new double[] { 1, 3 }, 0), DashCap = PenLineCap.Round };
                dots.Freeze();
                dc.DrawRoundedRectangle(null, dots, inner, 0.75 * u, 0.75 * u);
            }

            if (text.Name.Length > 0)
            {
                var tag = new Rect(1.4 * u, 0, NameWidth(0.83 * u, 0.9 * u, 6.2 * u), 1.8 * u);
                Box(tag, u, Solid(color), Brushes.White, 0.14 * u);
                Centered(text.Name, 0.83 * u, tag, IsLight(color) && color.G > 170 ? ink : Colors.White);
            }
            Body(window, ink);

            var heart = Geometry.Parse("M16,29 C-14,9 4,-6 16,6 C28,-6 46,9 16,29 Z").Clone();
            heart.Transform = new MatrixTransform(0.024 * u, 0, 0, 0.024 * u, w - 1.95 * u, h - 1.6 * u);
            dc.DrawGeometry(Solid(color), null, heart);
        }

        public void Plain()
        {
            dc.DrawRectangle(Gradient(Fade(Colors.Black, 0), Fade(Colors.Black, 0.85), vertical: true, (Fade(Colors.Black, 0.62), 0.45)), null, new Rect(0, 0, w, h));
            double left = 0.135 * w, width = w - 2 * left, bottom = h - 1.1 * u;
            double header = text.Name.Length > 0 ? 1.95 * u : 0;
            var ft = Fit(text.Text, u, new Size(width, Math.Max(1, bottom - header - 0.6 * u)), Colors.White, TextAlignment.Left, 1.6);
            // 2行ぶんの高さを確保して、1行でも名前の位置が下がりすぎないようにする。
            double top = Math.Max(0, bottom - Math.Max(ft.Height, 3.2 * u));
            dc.DrawText(ft, new Point(left, top));
            if (header <= 0) return;

            double lineY = top - 0.32 * u;
            var name = Format(text.Name, _font, 0.9 * u, Solid(color));
            dc.DrawText(name, new Point(left, lineY - 0.2 * u - name.Height));
            dc.DrawRectangle(Gradient(color, Fade(color, 0), vertical: false), null, new Rect(left, lineY, Math.Max(name.Width * 1.6, width * 0.4), Math.Max(0.5, 0.048 * u)));
        }

        /// <summary>角丸の箱の外周を、上辺の中央から時計回りに s 進んだ点。</summary>
        private static Point PerimeterPoint(Rect box, double r, double s)
        {
            double x = box.Width / 2 - r, y = box.Height / 2 - r, arc = r * Math.PI / 2; // 直線部分の半分と、角1つの長さ
            double length = 4 * (x + y + arc);
            s = (s % length + length) % length;
            var center = new Point(box.X + box.Width / 2, box.Y + box.Height / 2);
            // 四半周ごとに、辺の後半 → 角 → 次の辺の前半 と進む。
            Vector along = new(1, 0), outward = new(0, -1);
            for (double first = x, second = y; ; (first, second) = (second, first))
            {
                double quarter = first + arc + second;
                if (s <= quarter)
                {
                    var next = along; // 次の辺の外向き
                    if (s <= first) return center + along * s + outward * (second + r);
                    if (s >= first + arc) return center + next * (first + r) + outward * (second - (s - first - arc));
                    double t = (s - first) / r;
                    return center + along * first + outward * second + (outward * Math.Cos(t) + next * Math.Sin(t)) * r;
                }
                s -= quarter;
                (along, outward) = (-outward, along);
            }
        }

        /// <summary>中心から見て angle 度の向きにある外周の点までの、外周に沿った長さ。</summary>
        private static double PerimeterAt(Rect box, double r, double angle)
        {
            double lo = 0, hi = 2 * (box.Width + box.Height) - 8 * r + 2 * Math.PI * r;
            angle = (angle % 360 + 360) % 360;
            for (int i = 0; i < 40; i++)
            {
                double mid = (lo + hi) / 2;
                var p = PerimeterPoint(box, r, mid);
                double at = (Math.Atan2(p.X - (box.X + box.Width / 2), box.Y + box.Height / 2 - p.Y) * 180 / Math.PI + 360) % 360;
                if (at < angle) lo = mid; else hi = mid;
            }
            return (lo + hi) / 2;
        }

        public void Bubble()
        {
            Color ink = IsLight(color) ? Dark : Colors.White;
            double shorter = Math.Min(w, h), stroke = Math.Max(0.5, 0.0115 * shorter);
            // しっぽがどの向きでも収まるよう、本体は内側に置く。
            double margin = 0.2 * shorter;
            var body = new Rect(margin, margin, w - 2 * margin, h - 2 * margin);
            double radius = 0.48 * Math.Min(body.Width, body.Height);
            Geometry shape = new RectangleGeometry(body, radius, radius);

            var center = new Point(w / 2, h / 2);
            double angle = text.TailAngle * Math.PI / 180;
            var dir = new Vector(Math.Sin(angle), -Math.Cos(angle));
            double Reach(double halfW, double halfH) => Math.Min(
                Math.Abs(dir.X) < 1e-6 ? double.MaxValue : halfW / Math.Abs(dir.X),
                Math.Abs(dir.Y) < 1e-6 ? double.MaxValue : halfH / Math.Abs(dir.Y));
            var tip = center + dir * Reach(w / 2 - 2 * stroke, h / 2 - 2 * stroke);
            // 付け根の両端を外周の上に取り、中心とつないで本体に重ねる(継ぎ目に段が出ない)。
            double half = Math.Min(body.Width, body.Height) * text.TailWidth / 200;
            double at = PerimeterAt(body, radius, text.TailAngle);
            Point a = PerimeterPoint(body, radius, at + half), b = PerimeterPoint(body, radius, at - half);
            var bend = new Vector(-dir.Y, dir.X) * Math.Min(half, 0.09 * shorter) * 0.5; // 少し曲げて漫画らしくする
            var tail = new StreamGeometry();
            using (var g = tail.Open())
            {
                g.BeginFigure(a, isFilled: true, isClosed: true);
                g.QuadraticBezierTo(a + (tip - a) * 0.6 + bend * 0.5, tip, true, true);
                g.QuadraticBezierTo(b + (tip - b) * 0.6 + bend, b, true, true);
                g.LineTo(center, true, true);
            }
            shape = Geometry.Combine(shape, tail, GeometryCombineMode.Union, null, shorter * 0.0005, ToleranceType.Absolute);
            dc.DrawGeometry(Solid(color), Line(Solid(ink), stroke), shape);

            var area = new Rect(body.X + body.Width * 0.09, body.Y + body.Height * 0.1, body.Width * 0.82, body.Height * 0.8);
            var ft = Fit(text.Text, u, area.Size, ink, TextAlignment.Center, 1.5);
            dc.DrawText(ft, new Point(area.X, area.Y + (area.Height - ft.Height) / 2));
        }

        public void Choices()
        {
            var lines = ChoiceLines(text.Text);
            double button = h / (lines.Length + (lines.Length - 1) * ChoiceGap);
            Color soft = Mix(color, Colors.White, 0.22), ink = Mix(Color.FromRgb(0x3A, 0x26, 0x32), color, 0.22);
            for (int i = 0; i < lines.Length; i++)
            {
                var rect = new Rect(0, i * button * (1 + ChoiceGap), w, button);
                bool selected = i == 0;
                Box(rect, button, Solid(Fade(selected ? color : Colors.White, 0.92)), selected ? Brushes.White : Solid(soft), 0.04 * button);
                Centered(lines[i], Math.Min(u, button * 0.62), new Rect(rect.X + button * 0.5, rect.Y, Math.Max(1, w - button), button),
                    selected && !(IsLight(color) && color.G > 170) ? Colors.White : ink);
            }
        }

        public void TextOnly(double outline)
        {
            if (text.Text.Trim().Length == 0) return;
            // 箱は NaturalSize の比で作られているので、高さから文字の大きさを逆算する。
            var natural = NaturalSize(DecalShape.TextOnly, text)!.Value;
            double size = 100 * Math.Min(h / natural.Height, w / natural.Width);
            var ft = PlainText(text, size, Brushes.White);
            var glyphs = ft.BuildGeometry(new Point((w - ft.MaxTextWidth) / 2, (h - ft.Height) / 2));
            if (outline > 0.05)
                dc.DrawGeometry(null, Line(Solid(IsLight(color) ? Dark : Colors.White), 2 * size * outline / 100), glyphs);
            dc.DrawGeometry(Solid(color), null, glyphs);
        }
    }
}
