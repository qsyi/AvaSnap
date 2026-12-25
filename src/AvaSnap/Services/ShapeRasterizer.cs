using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AvaSnap.Services;

/// <summary>コード生成の「枠線」(写真の縁取り)を <see cref="ImageAdjustment.PixelBuffer"/>
/// にラスタライズする。画像ファイルの代わりにこのバッファをデカール
/// (<c>DecalLayer</c>、<c>IsFrame == true</c>)へ流し込むことで、画像を用意しなくても
/// 枠線をアバターの前後に合成できる。<see cref="ImageAdjustment.CreateSolidColor"/> /
/// <see cref="ImageAdjustment.CreateLinearGradient"/>(背景なしキャンバス用)と
/// 同じ「コード側で PixelBuffer を作る」系のヘルパー。
///
/// デカールのサイズ/色/太さ変更のたびに呼び直して <c>DecalLayer.Pixels</c> を
/// 差し替える運用(BlendDecalOnto 側は最近傍拡大なので、細い枠ほど元バッファ
/// 解像度の粗さが出る -- 変更時に出力に近い解像度で焼き直すのが前提)。
/// <see cref="RenderTargetBitmap"/> を使うので必ず UI スレッドから呼ぶこと。</summary>
public static class ShapeRasterizer
{
    /// <summary>焼き上げるバッファの1辺の上限。デカールを 4K キャンバス全面へ
    /// 伸ばしても、ここで頭打ちにして拡大は BlendDecalOnto 任せにする
    /// (枠はわずかに甘くなるが実用範囲。出力解像度での焼き直しは
    /// ControlPanelWindow.EnsureFrameRenderBuffer 側)。</summary>
    private const int MaxRasterDimension = 2400;

    /// <summary>枠線以外は1画素ずつ計算するので、編集中のプレビュー用は小さめに焼く
    /// (確定時の出力は EnsureFrameRenderBuffer が出力解像度で焼き直す)。</summary>
    private const int MaxPaintedPreviewDimension = 1100;

    /// <summary><paramref name="shape"/> を描く。枠線と文字は UI スレッドから呼ぶこと。</summary>
    public static ImageAdjustment.PixelBuffer Rasterize(DecalShape shape, int width, int height, Color color, double amount, DecalText? text = null, DecalFade? fade = null, DecalStyle? style = null) =>
        shape == DecalShape.Frame ? RasterizeFrame(width, height, color, amount, style?.Corner ?? 0)
            : text is not null ? DecalTextRenderer.Render(shape, Math.Clamp(width, 2, 4096), Math.Clamp(height, 2, 4096), color, amount, text)
            : DecalShapes.Render(shape, Math.Clamp(width, 2, 4096), Math.Clamp(height, 2, 4096), color, amount, fade, style ?? DecalShapes.Spec(shape).Style);

    /// <summary>デカールの表示サイズ(写真ピクセル空間の幅/高さ)から、
    /// 焼き上げるバッファの解像度を決める。長辺を <see cref="MaxRasterDimension"/>
    /// で頭打ちにしつつ、それ未満なら等倍で焼く。</summary>
    public static (int Width, int Height) RasterSizeFor(double displayWidth, double displayHeight, DecalShape shape = DecalShape.Frame)
    {
        double longSide = Math.Max(displayWidth, displayHeight);
        int cap = shape == DecalShape.Frame || DecalShapes.Spec(shape).HasText ? MaxRasterDimension : MaxPaintedPreviewDimension;
        double scale = longSide > cap ? cap / longSide : 1.0;
        int w = Math.Max(2, (int)Math.Round(displayWidth * scale));
        int h = Math.Max(2, (int)Math.Round(displayHeight * scale));
        return (w, h);
    }

    /// <summary>(<paramref name="width"/> x <paramref name="height"/>) の BGRA32
    /// バッファへ枠線を描く。線幅は短辺に対する <paramref name="strokePercent"/>
    /// パーセント(拡縮しても見た目の細さが一定になるよう、レンダー解像度が
    /// 確定したこの時点で実ピクセルへ変換する)。</summary>
    public static ImageAdjustment.PixelBuffer RasterizeFrame(int width, int height, Color color, double strokePercent, double corner = 0)
    {
        width = Math.Clamp(width, 2, 4096);
        height = Math.Clamp(height, 2, 4096);

        var fill = new SolidColorBrush(color);
        fill.Freeze();
        double shorter = Math.Min(width, height);
        double stroke = Math.Max(1.0, shorter * strokePercent / 100.0);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            if (corner > 0)
            {
                // 外側と内側を別の丸みで抜く(線が太くても外側の角が丸いまま残る)。
                double radius = shorter * Math.Min(corner, 100) / 200, inner = Math.Max(0, radius - stroke);
                var ring = new GeometryGroup { FillRule = FillRule.EvenOdd };
                ring.Children.Add(new RectangleGeometry(new Rect(0, 0, width, height), radius, radius));
                if (shorter > 2 * stroke)
                    ring.Children.Add(new RectangleGeometry(new Rect(stroke, stroke, width - 2 * stroke, height - 2 * stroke), inner, inner));
                dc.DrawGeometry(fill, null, ring);
            }
            else
            {
                var pen = new Pen(fill, stroke);
                pen.Freeze();
                double inset = stroke / 2.0; // 線の外縁をバッファの端(0 と width/height)にそろえる
                dc.DrawRectangle(null, pen, new Rect(inset, inset, width - stroke, height - stroke));
            }
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        // PrepareBuffer が Pbgra32 -> Bgra32 変換でアルファの乗算を解除するので、
        // BlendDecalOnto が期待するストレートアルファのバッファになる。
        return ImageAdjustment.PrepareBuffer(rtb);
    }
}
