namespace AvaSnap.Services;

/// <summary>図形デカールの細かい形(プロジェクトにも保存される)。値の意味は <see cref="DecalKnobs"/> の
/// 各つまみを参照。どの種類も自分に関係する値だけを使う。</summary>
public sealed record DecalStyle(
    double Corner = 0, double Points = 5, double Sharpness = 50, double Phase = 40,
    double Rays = 28, double Hole = 40, double PatternAngle = 45,
    double Rainbow = 50, double Border = 3.5,
    double Count = 1, double Spread = 60, double SizeVariation = 50);

/// <summary>全デカール共通の効果(0..100、0 = なし)。</summary>
public sealed record DecalEffects(double Shadow = 0, double Blur = 0, double Outline = 0, double Glow = 0)
{
    public static readonly DecalEffects None = new();
}

/// <summary>1つのデカールの、つまみで変えられる設定ひとまとめ。</summary>
public sealed record DecalParams(DecalText? Text, DecalFade? Fade, DecalStyle Style);

/// <summary>種類ごとに出すつまみ1本。</summary>
public sealed record DecalKnob(
    string Label, string Tip, double Min, double Max, string Unit,
    Func<DecalParams, double> Get, Func<DecalParams, double, DecalParams> Set,
    double Step = 1, bool OnlyWhenScattered = false, bool ChangesPixels = true);

/// <summary>どの種類にどのつまみを出すか。</summary>
public static class DecalKnobs
{
    public static IReadOnlyList<DecalKnob> For(DecalShape shape) => shape switch
    {
        DecalShape.Star => [Points, Sharpness, .. Scatter],
        DecalShape.Flower => [Petals, .. Scatter],
        DecalShape.Sparkle => [Sharpness, .. Scatter],
        DecalShape.Moon => [Phase, .. Scatter],
        DecalShape.Box => [Corner, .. Scatter],
        DecalShape.Heart or DecalShape.Circle or DecalShape.Triangle => Scatter,
        DecalShape.HoloStar => [Points, Sharpness, Rainbow, Border, .. Scatter],
        DecalShape.HoloSparkle => [Sharpness, Rainbow, Border, .. Scatter],
        DecalShape.HoloHeart => [Rainbow, Border, .. Scatter],
        DecalShape.Frame => [Corner],
        DecalShape.Tape => [PatternAngle],
        DecalShape.HalftoneFade => [FadeAngle, FadeWidth],
        DecalShape.Sunburst => [Rays, Hole],
        DecalShape.NovelClassic or DecalShape.NovelPop => [WindowOpacity, LineSpacing, LetterSpacing],
        DecalShape.NovelPlain => [Shade, LineSpacing, LetterSpacing],
        DecalShape.SpeechBubble => [TailAngle, TailWidth, TailLength, Roundness, LineSpacing, LetterSpacing],
        DecalShape.Choices => [LineSpacing with { Label = "ボタンの間隔", Tip = "ボタンどうしの間隔" }, LetterSpacing],
        DecalShape.TextOnly => [LineSpacing, LetterSpacing],
        _ => [],
    };

    private static DecalKnob Styled(string label, string tip, double min, double max, string unit,
        Func<DecalStyle, double> get, Func<DecalStyle, double, DecalStyle> set, double step = 1) =>
        new(label, tip, min, max, unit, p => get(p.Style), (p, v) => p with { Style = set(p.Style, v) }, step);

    private static DecalKnob Worded(string label, string tip, double min, double max, string unit,
        Func<DecalText, double> get, Func<DecalText, double, DecalText> set) =>
        new(label, tip, min, max, unit, p => get(p.Text!), (p, v) => p with { Text = set(p.Text!, v) });

    private static readonly DecalKnob Corner = Styled("角の丸み", "角をどれだけ丸くするか", 0, 100, "%", s => s.Corner, (s, v) => s with { Corner = v });
    private static readonly DecalKnob Points = Styled("角の数", "とがった先の数", 3, 12, "", s => s.Points, (s, v) => s with { Points = v });
    private static readonly DecalKnob Petals = Styled("花びらの数", "花びらの数", 3, 12, "", s => s.Points, (s, v) => s with { Points = v });
    private static readonly DecalKnob Sharpness = Styled("とがり具合", "大きいほど細く鋭くなる", 0, 100, "%", s => s.Sharpness, (s, v) => s with { Sharpness = v });
    private static readonly DecalKnob Phase = Styled("満ち欠け", "0 で細い三日月、100 で満月", 0, 100, "%", s => s.Phase, (s, v) => s with { Phase = v });
    private static readonly DecalKnob Rays = Styled("線の本数", "放射線の本数", 6, 100, "", s => s.Rays, (s, v) => s with { Rays = v });
    private static readonly DecalKnob Hole = Styled("中央の空き", "線の出ない中央の広さ", 0, 100, "%", s => s.Hole, (s, v) => s with { Hole = v });
    private static readonly DecalKnob PatternAngle = Styled("柄の角度", "しま模様の向き(0 で縦じま、90 で横じま)", 0, 180, "°", s => s.PatternAngle, (s, v) => s with { PatternAngle = v });
    private static readonly DecalKnob Rainbow = Styled("虹の濃さ", "虹色のあざやかさ", 0, 100, "%", s => s.Rainbow, (s, v) => s with { Rainbow = v });
    private static readonly DecalKnob Border = Styled("白フチの太さ", "シールの白いフチの太さ", 0, 12, "%", s => s.Border, (s, v) => s with { Border = v }, step: 0.5);

    /// <summary>散らす設定は貼る位置だけの話なので、図形の描き直しは要らない。</summary>
    private static readonly DecalKnob[] Scatter =
    [
        Styled("散らす数", "2以上で、写真の上に同じ図形を散らす", 1, 60, "個", s => s.Count, (s, v) => s with { Count = v }) with { ChangesPixels = false },
        Styled("散らばり", "散らす範囲の広さ(100 で写真全体)", 0, 100, "%", s => s.Spread, (s, v) => s with { Spread = v }) with { ChangesPixels = false, OnlyWhenScattered = true },
        Styled("大きさの差", "散らした図形の大きさのばらつき", 0, 100, "%", s => s.SizeVariation, (s, v) => s with { SizeVariation = v }) with { ChangesPixels = false, OnlyWhenScattered = true },
    ];

    private static readonly DecalKnob FadeAngle = new("網点の角度", "点が消えていく向き(上が0、時計回り)", 0, 360, "°",
        p => p.Fade!.Angle, (p, v) => p with { Fade = p.Fade! with { Angle = v } });
    private static readonly DecalKnob FadeWidth = new("網点の幅", "点が消えていくグラデーションの幅", 10, 200, "%",
        p => p.Fade!.Width, (p, v) => p with { Fade = p.Fade! with { Width = v } });

    private static readonly DecalKnob TailAngle = Worded("しっぽの角度", "しっぽが吹き出しの外周のどこに付くか(上が0、時計回り)", 0, 360, "°", t => t.TailAngle, (t, v) => t with { TailAngle = v });
    private static readonly DecalKnob TailWidth = Worded("しっぽの幅", "しっぽの付け根の幅", 5, 100, "%", t => t.TailWidth, (t, v) => t with { TailWidth = v });
    private static readonly DecalKnob TailLength = Worded("しっぽの長さ", "しっぽの長さ(吹き出し本体の大きさは変わらない)", 10, 300, "%", t => t.TailLength, (t, v) => t with { TailLength = v });
    private static readonly DecalKnob Roundness = Worded("本体の丸み", "0 で四角、100 で楕円", 0, 100, "%", t => t.Roundness, (t, v) => t with { Roundness = v });
    private static readonly DecalKnob WindowOpacity = Worded("窓の不透明度", "文字は濃いまま、窓だけを薄くする", 0, 100, "%", t => t.WindowOpacity, (t, v) => t with { WindowOpacity = v });
    private static readonly DecalKnob Shade = Worded("下の暗さ", "文字の後ろの暗さ", 0, 100, "%", t => t.Shade, (t, v) => t with { Shade = v });
    private static readonly DecalKnob LineSpacing = Worded("行間", "行と行の間隔", 60, 250, "%", t => t.LineSpacing, (t, v) => t with { LineSpacing = v });
    private static readonly DecalKnob LetterSpacing = Worded("字間", "文字と文字の間隔", -20, 100, "%", t => t.LetterSpacing, (t, v) => t with { LetterSpacing = v });
}
