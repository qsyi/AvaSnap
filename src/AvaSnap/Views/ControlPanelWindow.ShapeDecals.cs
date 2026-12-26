using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AvaSnap.Services;

namespace AvaSnap.Views;

// ---- 図形デカール: 画像ファイルを使わず、コード側で描いた図形(枠線・シール・
//      紙・網点など。種類は DecalShapes.All)を DecalLayer.Pixels へ流し込む。
//      追加後は通常の画像デカールと同じ配置モード(移動+回転ギズモ、レイヤー
//      並べ替え、アバター前後)に乗る。違いは (1) DecalLayer.IsFrame、
//      (2) リサイズは 角=アス比固定 / 辺=その軸だけ変更(DecalHandle_MouseMove
//      の分岐)、(3) サイズ/色/太さを変えると RerasterizeShapeDecal で焼き直す、
//      の3点。色UIはアプリ内の他のカラーピッカー(BlankCanvasColor 等)と同じ
//      色相環+明度+hex+スポイト+プリセットで、共通ヘルパー
//      (GetColorWheelBitmap/RgbToHsv/HsvToRgb/PositionColorWheelCursor/
//      TryParseHexColor)を再利用する。永続化/Undo 対象外なのも画像デカールと同じ。 ----
public partial class ControlPanelWindow
{
    /// <summary>「図形を追加」: 実際の見た目を並べたタイルから選ばせる。</summary>
    private void AddShapeDecalButton_Click(object sender, RoutedEventArgs e)
    {
        if (ShapeDecalTiles.Children.Count == 0)
            foreach (var spec in DecalShapes.All.Where(s => !s.HasText)) ShapeDecalTiles.Children.Add(BuildShapeTile(spec));
        AddShapeDecalPopup.IsOpen = true;
    }

    private Button BuildShapeTile(DecalShapeSpec spec)
    {
        // 小さいタイルでも特徴が見えるよう、細い線や点は太らせて描く。
        bool fine = spec.StaysInCanvas || spec.Shape == DecalShape.HalftoneFade;
        double amount = fine ? Math.Min(spec.AmountMax, spec.Amount * 3) : spec.Amount;
        double tw = spec.Square ? 104 : 152, th = spec.Square ? 104 : Math.Clamp(152 * spec.HeightFraction / spec.WidthFraction * 9 / 16, 30, 86);
        ImageAdjustment.PixelBuffer pixels;
        if (spec.HasText)
        {
            // 小さいタイルでも文字の雰囲気が分かるよう、正方形に近いキャンバスに置いた形を縮めて見せる。
            var (w, h, size) = InitialTextLayout(spec, 1100, 1080, spec.Sample!);
            pixels = ShapeRasterizer.Rasterize(spec.Shape, (int)w, (int)h, spec.Color, size, spec.Sample);
        }
        else pixels = ShapeRasterizer.Rasterize(spec.Shape, (int)tw, (int)th, spec.Color, amount);

        var stack = new StackPanel { Width = 88 };
        stack.Children.Add(new Border
        {
            Height = 60, CornerRadius = new CornerRadius(6), Padding = new Thickness(5),
            Background = new SolidColorBrush(Color.FromRgb(60, 60, 68)), // 白い図形も見える下地
            Child = new Image { Source = MakeShapeThumbnail(pixels), Stretch = Stretch.Uniform },
        });
        stack.Children.Add(new TextBlock
        {
            Text = spec.Name, FontSize = 11, Margin = new Thickness(0, 4, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
        });
        var button = new Button
        {
            Style = (Style)FindResource("ProjectCardButton"),
            Content = stack,
            Margin = new Thickness(3),
        };
        button.Click += (_, _) =>
        {
            AddShapeDecalPopup.IsOpen = AddTextDecalPopup.IsOpen = false;
            AddShapeDecal(spec);
        };
        return button;
    }

    private void AddShapeDecal(DecalShapeSpec spec)
    {
        if (_photoPixelBuffer is not { } photo) return;

        EndDecalTextEdit(); // 前のデカールの入力は別の Undo ステップにする
        _undo.BeginChange(); // 追加(+未確定枠の入れ替え)を1 Undo ステップに

        // 縁取りは重ねて使わないので、追加したばかりの未確定の縁取りは入れ替える。
        // それ以外(シール等)は配置中のものを確定して、続けて追加できるようにする。
        if (_isDecalPlacementModeActive && _placingDecal is { } placing)
        {
            if (!_editingExistingDecal && placing.StaysInCanvas && spec.StaysInCanvas) RemoveDecal(placing);
            else ExitDecalPlacementMode();
        }

        var crop = GetDisplayedCropRect(photo.Width, photo.Height);
        double shorter = Math.Min(crop.Width, crop.Height);
        double w = (spec.Square ? shorter : crop.Width) * spec.WidthFraction;
        double h = (spec.Square ? shorter : crop.Height) * spec.HeightFraction;
        double amount = spec.Amount;
        // 続けて追加するときは、直前に使った名前とフォントを引き継ぐ。
        var text = spec.Sample is { } sample
            ? sample with { Name = spec.HasName ? _lastDecalName ?? sample.Name : "", Font = _lastDecalFont }
            : null;
        if (text is not null) (w, h, amount) = InitialTextLayout(spec, crop.Width, crop.Height, text);
        var (rw, rh) = ShapeRasterizer.RasterSizeFor(w, h, spec.Shape);
        var pixels = ShapeRasterizer.Rasterize(spec.Shape, rw, rh, spec.Color, amount, text, spec.Fade, spec.Style);

        var decal = new DecalLayer
        {
            Pixels = pixels,
            Thumbnail = MakeShapeThumbnail(pixels),
            X = crop.Left + crop.Width / 2 - w / 2,
            Y = spec.AlignBottom ? crop.Top + crop.Height - h - shorter * spec.BottomMargin : crop.Top + crop.Height / 2 - h / 2,
            Width = w,
            Height = h,
            Rotation = spec.Rotation,
            IsFrame = true,
            Shape = spec.Shape,
            ShapeColor = spec.Color,
            ShapeStrokePercent = amount,
            Text = text,
            Fade = spec.Fade,
            Style = spec.Style,
        };
        if (spec.HasTail)
        {
            // 中央だとアバターに重なるので、しっぽが中央を向く右上に置く。
            decal.X = crop.Left + crop.Width - w - shorter * 0.03;
            decal.Y = crop.Top + shorter * 0.03;
        }
        if (spec.BehindAvatar) _decalLayerOrder.Insert(_decalLayerOrder.IndexOf(null), decal);
        else _decalLayerOrder.Add(decal);
        RebuildDecalStrip();
        EnterDecalPlacementMode(decal); // ここから UpdateShapeDecalPanel() も呼ばれる
        _undo.CommitChange();
        if (text is not null) FocusDecalText();
    }

    /// <summary>今のサイズ/色/太さで図形バッファを焼き直して差し替える。
    /// リサイズ確定時(DecalHandle_MouseLeftButtonUp)と色/太さ変更時に呼ぶ。</summary>
    private void RerasterizeShapeDecal(DecalLayer decal)
    {
        if (!decal.IsFrame) return;
        var (rw, rh) = ShapeRasterizer.RasterSizeFor(decal.Width, decal.Height, decal.Shape);
        decal.Pixels = ShapeRasterizer.Rasterize(decal.Shape, rw, rh, decal.ShapeColor, decal.ShapeStrokePercent, decal.Text, decal.Fade, decal.Style);
        decal.Thumbnail = MakeShapeThumbnail(decal.Pixels);
        RebuildDecalStrip();
        ScheduleCompositeRender();
    }

    private static BitmapSource MakeShapeThumbnail(ImageAdjustment.PixelBuffer buffer)
    {
        double shrink = Math.Min(1.0, 160.0 / Math.Max(buffer.Width, buffer.Height));
        var small = ImageAdjustment.ResizeArea(buffer,
            Math.Max(1, (int)(buffer.Width * shrink)), Math.Max(1, (int)(buffer.Height * shrink)));
        var wb = new WriteableBitmap(small.Width, small.Height, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, small.Width, small.Height), small.Pixels, small.Stride, 0);
        wb.Freeze();
        return wb;
    }

    // ---- 配置モード中に「デカール」カードへ出す図形プロパティパネル
    //      (枠線の色 + 太さ)。画像デカール配置中や配置モード外では隠す。 ----

    private void UpdateShapeDecalPanel()
    {
        // 不透明度は画像/枠線とも配置中は常に表示。
        if (_isDecalPlacementModeActive && _placingDecal is { } placing)
        {
            DecalOpacityRow.Visibility = Visibility.Visible;
            _suppressEventsDepth++;
            DecalOpacitySlider.Value = placing.Opacity * 100;
            _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        }
        else
        {
            DecalOpacityRow.Visibility = Visibility.Collapsed;
        }
        UpdateDecalEffectRows();

        if (_isDecalPlacementModeActive && _placingDecal is { IsFrame: true } decal)
        {
            ShapeDecalPanel.Visibility = Visibility.Visible;

            _suppressEventsDepth++;
            SyncShapeDecalColorUI(decal);
            var spec = DecalShapes.Spec(decal.Shape);
            ShapeDecalAmountLabel.Text = spec.AmountLabel;
            ShapeDecalStrokeSlider.Minimum = spec.AmountMin;
            ShapeDecalStrokeSlider.Maximum = spec.AmountMax;
            ShapeDecalStrokeSlider.Value = decal.ShapeStrokePercent;
            _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
            UpdateDecalTextPanel(decal, spec);
            UpdateDecalKnobRows(decal);
            // 位置確定前に色/太さを触れるよう、パネルを表示したら見える位置まで
            // スクロールする(カード列のロックは解除済み。RefreshSliderLockState)。
            Dispatcher.BeginInvoke(new Action(() => ShapeDecalPanel.BringIntoView()),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
        else
        {
            ShapeDecalPanel.Visibility = Visibility.Collapsed;
            ShapeDecalColorPopup.IsOpen = false;
            DecalFontPopup.IsOpen = false;
        }
    }

    private void DecalOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        if (_placingDecal is not { } d) return;
        d.Opacity = Math.Clamp(e.NewValue / 100.0, 0, 1);
        ScheduleCompositeRender();
    }

    private double _shapeDecalHue, _shapeDecalSat;
    private bool _isDraggingShapeDecalColorWheel;

    private bool _shapeColorPopupIsOutline; // 色選びのポップアップが、図形の色ではなくフチの色を選んでいる

    private void ShapeDecalColorButton_Click(object sender, RoutedEventArgs e) => OpenShapeColorPopup(outline: false);
    private void DecalOutlineColorButton_Click(object sender, RoutedEventArgs e) => OpenShapeColorPopup(outline: true);

    private void OpenShapeColorPopup(bool outline)
    {
        _shapeColorPopupIsOutline = outline;
        ShapeDecalColorPopupTitle.Text = outline ? "フチの色" : "色";
        ShapeDecalColorPopup.PlacementTarget = outline ? DecalOutlineColorButton : ShapeDecalColorButton;
        ShapeDecalColorWheel.Source = GetColorWheelBitmap();
        if (_placingDecal is { IsFrame: true } decal)
        {
            _suppressEventsDepth++;
            SyncShapeDecalColorUI(decal);
            _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        }
        ShapeDecalColorPopup.IsOpen = true;
    }

    private void ShapeDecalColorEyedropperButton_Click(object sender, RoutedEventArgs e) => BeginColorPick(ColorPickTarget.ShapeDecal);
    private void DecalOutlineColorEyedropperButton_Click(object sender, RoutedEventArgs e) => BeginColorPick(ColorPickTarget.DecalOutline);

    private void ShapeDecalColorWheel_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingShapeDecalColorWheel = true;
        _isCompositeDragging = true; // ドラッグ中は出力解像度での焼き直しを省く
        _undo.BeginChange(); // 色相環ドラッグ1回=1 Undo ステップ
        ShapeDecalColorWheel.CaptureMouse();
        UpdateShapeDecalColorFromWheel(e.GetPosition(ShapeDecalColorWheel));
    }

    private void ShapeDecalColorWheel_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingShapeDecalColorWheel) return;
        UpdateShapeDecalColorFromWheel(e.GetPosition(ShapeDecalColorWheel));
    }

    private void ShapeDecalColorWheel_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingShapeDecalColorWheel) return;
        _isDraggingShapeDecalColorWheel = false;
        ShapeDecalColorWheel.ReleaseMouseCapture();
        _isCompositeDragging = false;
        ScheduleCompositeRender();
        _undo.CommitChange();
    }

    private void UpdateShapeDecalColorFromWheel(Point p)
    {
        double center = (ColorWheelSize - 1) / 2.0;
        double dx = p.X - center, dy = p.Y - center;
        double dist = Math.Sqrt(dx * dx + dy * dy) / center;
        _shapeDecalHue = (Math.Atan2(dy, dx) * 180.0 / Math.PI + 360) % 360;
        _shapeDecalSat = Math.Clamp(dist, 0, 1);
        var (r, g, b) = HsvToRgb(_shapeDecalHue, _shapeDecalSat, ShapeDecalColorValueSlider.Value / 100.0);
        SetPopupColor(r, g, b);
    }

    private void ShapeDecalColorValueSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        var (r, g, b) = HsvToRgb(_shapeDecalHue, _shapeDecalSat, ShapeDecalColorValueSlider.Value / 100.0);
        SetPopupColor(r, g, b);
    }

    private void ShapeDecalColorHexBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (!TryParseHexColor(ShapeDecalColorHexBox.Text, out var r, out var g, out var b)) return;
        SetShapeDecalColor(r, g, b);
    }

    private void ShapeDecalColorPreset_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not string hex) return;
        if (!TryParseHexColor(hex, out var r, out var g, out var b)) return;
        _undo.BeginChange();
        SetPopupColor(r, g, b);
        _undo.CommitChange();
    }

    private void DecalOutlineColorHexBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (!TryParseHexColor(DecalOutlineColorHexBox.Text, out var r, out var g, out var b)) return;
        SetDecalOutlineColor(r, g, b);
    }

    /// <summary>色とフチの色の行、それと色選びのポップアップを、デカールの今の色に合わせる。</summary>
    private void SyncShapeDecalColorUI(DecalLayer decal)
    {
        var color = decal.ShapeColor;
        ShapeDecalColorSwatch.Background = new SolidColorBrush(color);
        ShapeDecalColorHexBox.Text = ToHexColor(color.R, color.G, color.B);

        bool hasOutline = decal is { Shape: DecalShape.TextOnly, Text: not null };
        DecalOutlineColorRow.Visibility = hasOutline ? Visibility.Visible : Visibility.Collapsed;
        if (hasOutline)
        {
            var outline = DecalTextRenderer.OutlineColor(decal.Text!, color);
            DecalOutlineColorSwatch.Background = new SolidColorBrush(outline);
            DecalOutlineColorHexBox.Text = ToHexColor(outline.R, outline.G, outline.B);
            if (_shapeColorPopupIsOutline) color = outline;
        }

        var (h, s, v) = RgbToHsv(color.R, color.G, color.B);
        _shapeDecalSat = s;
        if (s > 0.001) _shapeDecalHue = h;
        ShapeDecalColorValueSlider.Value = v * 100;
        PositionColorWheelCursor(ShapeDecalColorWheelCursor, _shapeDecalHue, _shapeDecalSat);
        ShapeDecalColorPreviewLarge.Background = new SolidColorBrush(color);
    }

    private void SetPopupColor(byte r, byte g, byte b)
    {
        if (_shapeColorPopupIsOutline) SetDecalOutlineColor(r, g, b);
        else SetShapeDecalColor(r, g, b);
    }

    private void SetShapeDecalColor(byte r, byte g, byte b)
    {
        if (_placingDecal is not { IsFrame: true } decal) return;
        decal.ShapeColor = Color.FromRgb(r, g, b);
        RefreshDecalColor(decal);
    }

    private void SetDecalOutlineColor(byte r, byte g, byte b)
    {
        if (_placingDecal is not { Shape: DecalShape.TextOnly, Text: { } text } decal) return;
        decal.Text = text with { OutlineRgb = r << 16 | g << 8 | b };
        RefreshDecalColor(decal);
    }

    private void RefreshDecalColor(DecalLayer decal)
    {
        _suppressEventsDepth++;
        SyncShapeDecalColorUI(decal);
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        RerasterizeShapeDecal(decal);
    }

    private void ShapeDecalStrokeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        if (_placingDecal is not { IsFrame: true } decal) return;
        decal.ShapeStrokePercent = e.NewValue;
        RerasterizeShapeDecal(decal);
    }
}
