using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AvaSnap.Views;

// ---- 合成結果の保存。通常保存 + 「分割 なし/2/3/4」セグメントによる横N等分保存
//      (継ぎ目に「分割時の余白」px を空ける)、プレビューの区切り線シミュレート、
//      保存後の「フォルダを開く」ボタン、保存ステータス通知(自動消去タイマー)。 ----
public partial class ControlPanelWindow
{
    /// <summary>フル解像度(VRChat スクショサイズ)の合成を PNG エンコードして書き出す ──
    /// 再合成と同程度に遅く、UI スレッドで同期実行すると保存中ずっと窓が固まる。
    /// _lastComposite は常に CompositeOverlayOntoPhoto/CropToAspect の凍結済み出力なので
    /// UI スレッド外でエンコードして安全。</summary>
    private async void SaveCompositeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastComposite is null) return;
        int splits = Math.Clamp(_splitCount, 1, MaxSplitCount);

        // 名前かぶり防止に日時を付ける(保存ダイアログの初期名。ユーザーは変更可)。
        string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string startExt = _saveAsJpeg ? ".jpg" : ".png";
        var defaultName = _photoPath is not null
            ? Path.GetFileNameWithoutExtension(_photoPath) + $"_avasnap_{ts}{startExt}"
            : $"avasnap_{ts}{startExt}";
        var dialog = new SaveFileDialog
        {
            Filter = "PNG画像 (*.png)|*.png|JPEG画像 (*.jpg)|*.jpg;*.jpeg",
            FilterIndex = _saveAsJpeg ? 2 : 1,
            DefaultExt = startExt,
            FileName = defaultName,
            InitialDirectory = _photoPath is not null ? Path.GetDirectoryName(_photoPath) ?? "" : "",
        };
        if (dialog.ShowDialog() != true) return;

        var (path, jpeg) = ResolveSaveFormat(dialog.FileName, dialog.FilterIndex == 2, _saveAsJpeg);
        _saveAsJpeg = jpeg;
        if (CurrentOutputImage() is not { } composite) return;
        int longEdge = _saveLongEdge;
        SaveCompositeButton.IsEnabled = false;
        try
        {
            string dir = Path.GetDirectoryName(path) ?? "";
            string stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
            int gap = _splitGapPx;
            var (error, count, w, h) = await Task.Run(() =>
            {
                var output = PrepareForSave(composite, longEdge, jpeg);
                if (splits <= 1)
                    return (TrySaveImage(output, path, jpeg), 1, output.PixelWidth, output.PixelHeight);
                var (splitError, done) = SaveCompositeSplit(output, dir, stem, ext, jpeg, splits, gap);
                return (splitError, done, output.PixelWidth, output.PixelHeight);
            });
            if (error is null) _lastSavedCompositePath = splits <= 1 ? path : Path.Combine(dir, $"{stem}_1{ext}");
            ShowCompositeSaveStatus(
                error ?? (splits <= 1 ? $"保存: {Ellipsize(Path.GetFileName(path), 16)}({w}×{h})" : $"{count}枚保存しました"),
                success: error is null);
        }
        finally
        {
            SaveCompositeButton.IsEnabled = true;
        }
    }

    private bool _saveAsJpeg;    // 直前に選んだ形式を次の保存ダイアログの初期値にする
    private int _saveLongEdge;   // 保存画像の長辺(px)。0 = 原寸
    private bool _saveSizeFromAspect; // 「VRCサムネ用」に合わせて自動で 1200 にした状態か

    /// <summary>保存されるべき画像(切り抜き済み)。切り抜き/アバター配置モード中の
    /// プレビューは切り抜き前を表示しているので、ここで切り抜く。</summary>
    private WriteableBitmap? CurrentOutputImage() =>
        _lastComposite is { } c ? (_lastCompositeUncropped ? ApplyCanvasCrop(c) : c) : null;

    /// <summary>保存ダイアログの結果から形式と最終パスを決める。拡張子が初期値から変わって
    /// いれば(手入力か、種類の切り替えで変わった)それを、変わっていなければ選んだ種類を優先。</summary>
    private static (string Path, bool Jpeg) ResolveSaveFormat(string path, bool filterIsJpeg, bool startedAsJpeg)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        bool isJpeg = ext is ".jpg" or ".jpeg", isPng = ext == ".png";
        bool jpeg = (isJpeg || isPng) && isJpeg != startedAsJpeg ? isJpeg : filterIsJpeg;
        if (jpeg ? isJpeg : isPng) return (path, jpeg);

        // 付け替えた名前はダイアログの上書き確認を通っていないので、既存ファイルは避ける。
        string stem = isJpeg || isPng ? path[..^ext.Length] : path;
        string newExt = jpeg ? ".jpg" : ".png", result = stem + newExt;
        for (int n = 2; File.Exists(result); n++) result = $"{stem}_{n}{newExt}";
        return (result, jpeg);
    }

    /// <summary>保存サイズへ縮小し(元より大きくはしない)、JPEG なら透明部分を白で埋める。</summary>
    private static BitmapSource PrepareForSave(BitmapSource src, int longEdge, bool jpeg)
    {
        double scale = longEdge > 0 ? Math.Min(1.0, longEdge / (double)Math.Max(src.PixelWidth, src.PixelHeight)) : 1.0;
        if (scale >= 1.0 && !jpeg) return src;

        var buffer = Services.ImageAdjustment.PrepareBuffer(src);
        if (scale < 1.0)
            buffer = Services.ImageAdjustment.ResizeArea(buffer,
                Math.Max(1, (int)Math.Round(src.PixelWidth * scale)), Math.Max(1, (int)Math.Round(src.PixelHeight * scale)));
        if (jpeg)
        {
            var p = (byte[])buffer.Pixels.Clone();
            for (int i = 0; i < p.Length; i += 4)
            {
                int a = p[i + 3];
                if (a == 255) continue;
                for (int c = 0; c < 3; c++) p[i + c] = (byte)((p[i + c] * a + 255 * (255 - a)) / 255);
                p[i + 3] = 255;
            }
            buffer = buffer with { Pixels = p };
        }
        var result = BitmapSource.Create(buffer.Width, buffer.Height, 96, 96, PixelFormats.Bgra32, null, buffer.Pixels, buffer.Stride);
        result.Freeze();
        return result;
    }

    /// <summary>合成結果を横に <paramref name="splits"/> 等分し、各継ぎ目で合計
    /// <paramref name="gapPx"/> px 落として <c>dir\stem_1.png .. _N.png</c> へ
    /// 書き出す。両端の外側は落とさない。Task.Run 内から呼ぶ。</summary>
    private static (string? Error, int Count) SaveCompositeSplit(
        BitmapSource composite, string dir, string stem, string ext, bool jpeg, int splits, int gapPx)
    {
        int w = composite.PixelWidth, h = composite.PixelHeight, stride = w * 4;
        var buf = new byte[stride * h];
        composite.CopyPixels(buf, stride, 0);
        int gap = Math.Clamp(gapPx, 0, Math.Max(0, w / splits - 2));

        int done = 0;
        for (int k = 0; k < splits; k++)
        {
            int nat0 = (int)((long)w * k / splits);
            int nat1 = (int)((long)w * (k + 1) / splits);
            int x0 = nat0 + (k > 0 ? gap - gap / 2 : 0);   // 左の継ぎ目ぶん内側へ
            int x1 = nat1 - (k < splits - 1 ? gap / 2 : 0); // 右の継ぎ目ぶん内側へ
            int cw = x1 - x0;
            if (cw <= 0) continue;
            var sub = new byte[cw * 4 * h];
            for (int y = 0; y < h; y++)
                Array.Copy(buf, y * stride + x0 * 4, sub, y * cw * 4, cw * 4);
            var frame = BitmapSource.Create(cw, h, composite.DpiX, composite.DpiY, composite.Format, null, sub, cw * 4);
            if (TrySaveImage(frame, Path.Combine(dir, $"{stem}_{k + 1}{ext}"), jpeg) is { } error) return (error, done);
            done++;
        }
        return (null, done);
    }

    /// <summary>画像を書き出す。成功なら null、失敗ならユーザー向けの理由。一時ファイルへ
    /// 書いてから差し替えるので、途中で失敗しても上書き先の元ファイルは壊れない。</summary>
    private static string? TrySaveImage(BitmapSource src, string path, bool jpeg)
    {
        string tmp = path + ".tmp";
        try
        {
            BitmapEncoder encoder = jpeg ? new JpegBitmapEncoder { QualityLevel = 95 } : new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(src));
            using (var stream = File.Create(tmp)) encoder.Save(stream);
            File.Move(tmp, path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or InvalidOperationException or System.Security.SecurityException
            or System.Runtime.InteropServices.ExternalException)
        {
            try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            return ex is UnauthorizedAccessException or System.Security.SecurityException
                ? "この場所には書き込めません。別のフォルダを選んでください。"
                : "保存に失敗しました。空き容量や、ファイルが他のアプリで開かれていないかを確認してください。";
        }
    }

    // ---- 保存サイズ ----

    private void SaveSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SaveSizeCombo.SelectedItem is not ComboBoxItem { Tag: string tag } || !int.TryParse(tag, out int px)) return;
        _saveLongEdge = px;
        if (_suppressEvents) return;
        _saveSizeFromAspect = false; // 手で選んだら、比率に合わせた自動変更はしない
        UpdateSplitGuides();
        MarkProjectDirty();
    }

    private void SetSaveLongEdge(int px)
    {
        _suppressEventsDepth++;
        SaveSizeCombo.SelectedIndex = px switch { 3840 => 1, 1920 => 2, 1200 => 3, _ => 0 };
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        UpdateSplitGuides();
    }

    /// <summary>「VRCサムネ用」を選んだら 1200×900 で保存されるようにし、別の比率へ
    /// 変えたら元に戻す。保存サイズを手で選んでいる場合は触らない。</summary>
    private void SyncSaveSizeToAspect(bool userPicked)
    {
        bool vrc = _canvasAspectRatio == 1.3333;
        if (vrc && userPicked && _saveLongEdge == 0)
        {
            SetSaveLongEdge(1200);
            _saveSizeFromAspect = true;
        }
        else if (!vrc && _saveSizeFromAspect)
        {
            SetSaveLongEdge(0);
            _saveSizeFromAspect = false;
        }
    }

    /// <summary>長い文字列を中央省略("aaaa…zzz.png")して通知を短く保つ。</summary>
    private static string Ellipsize(string s, int max)
    {
        if (s.Length <= max) return s;
        int keep = Math.Max(1, (max - 1) / 2);
        return string.Concat(s.AsSpan(0, keep), "…", s.AsSpan(s.Length - keep));
    }

    // ---- 分割セグメント + 分割時の余白 ----

    private const int MaxSplitCount = 4;
    private const int MaxSplitGapPx = 200;
    private int _splitCount = 1;
    private int _splitGapPx = 12; // 各継ぎ目で落とす合計px(左右 gap/2 ずつ)

    private void SplitCountRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        if (sender is RadioButton { Tag: string tag } && int.TryParse(tag, out var n))
            _splitCount = Math.Clamp(n, 1, MaxSplitCount);
        RefreshSplitGapRowEnabled();
        UpdateSplitGuides();
        MarkProjectDirty();
    }

    private void SplitGapBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _splitGapPx = int.TryParse(SplitGapBox.Text, out var g) ? Math.Clamp(g, 0, MaxSplitGapPx) : 0;
        UpdateSplitGuides();
        MarkProjectDirty();
    }

    private void RefreshSplitGapRowEnabled()
    {
        bool on = _splitCount >= 2;
        SplitGapLabel.IsEnabled = SplitGapBox.IsEnabled = SplitGapUnit.IsEnabled = on;
    }

    /// <summary>プレビューに分割の区切りを描く。通常はプレビュー全体(=保存画像)を
    /// N 等分。切り抜きモード中はプレビューが未切り抜きなので、実際に保存される
    /// 切り抜き範囲の中でシミュレートする。「分割時の余白」ぶんの帯も重ねる。</summary>
    private void UpdateSplitGuides()
    {
        SplitGuideLayer.Children.Clear();
        if (_splitCount < 2 || _lastComposite is null
            || double.IsNaN(PreviewBorder.Width) || PreviewBorder.Width <= 0)
            return;

        double x0 = 0, y0 = 0, regionW = PreviewBorder.Width, regionH = PreviewBorder.Height;
        double outputW = _lastComposite.PixelWidth, outputH = _lastComposite.PixelHeight; // region が表す出力ピクセル寸法
        if (_isCropModeActive && _photoPixelBuffer is { } photo)
        {
            var crop = GetCanvasCropRect(photo.Width, photo.Height);
            double scale = PreviewBorder.Width / photo.Width;
            x0 = crop.Left * scale;
            y0 = crop.Top * scale;
            regionW = crop.Width * scale;
            regionH = crop.Height * scale;
            outputW = crop.Width;
            outputH = crop.Height;
        }
        // 余白は保存サイズへ縮小した後の px で落とす。
        if (_saveLongEdge > 0) outputW *= Math.Min(1.0, _saveLongEdge / Math.Max(outputW, outputH));

        // 保存時に落とす余白(px)をプレビュー座標へ。継ぎ目1本あたり合計 gap。
        double previewGap = outputW > 0
            ? Math.Clamp(_splitGapPx, 0, Math.Max(0, (int)outputW / _splitCount - 2)) * regionW / outputW
            : 0;

        // どんな画像色でも見えるよう「白い薄いスクリム + 白黒の破線(marching ants)」。
        for (int i = 1; i < _splitCount; i++)
        {
            double x = x0 + Math.Round(regionW * i / _splitCount);
            if (previewGap >= 1)
            {
                var band = new System.Windows.Shapes.Rectangle
                {
                    Width = previewGap, Height = regionH, Fill = SplitGuideScrimBrush, IsHitTestVisible = false,
                };
                Canvas.SetLeft(band, x - previewGap / 2);
                Canvas.SetTop(band, y0);
                SplitGuideLayer.Children.Add(band);
            }
            SplitGuideLayer.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = x, X2 = x, Y1 = y0, Y2 = y0 + regionH,
                Stroke = SplitGuideDashBlackBrush, StrokeThickness = 1.5,
                StrokeDashArray = SplitGuideDashArray, IsHitTestVisible = false,
            });
            SplitGuideLayer.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = x, X2 = x, Y1 = y0, Y2 = y0 + regionH,
                Stroke = SplitGuideDashWhiteBrush, StrokeThickness = 1.5,
                StrokeDashArray = SplitGuideDashArray, StrokeDashOffset = 3, IsHitTestVisible = false,
            });
        }
    }

    private static readonly SolidColorBrush SplitGuideScrimBrush = Frozen(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush SplitGuideDashBlackBrush = Frozen(Color.FromArgb(0xC0, 0, 0, 0));
    private static readonly SolidColorBrush SplitGuideDashWhiteBrush = Frozen(Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF));
    private static readonly DoubleCollection SplitGuideDashArray = FrozenDashes(3, 3);

    private static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static DoubleCollection FrozenDashes(params double[] d) { var c = new DoubleCollection(d); c.Freeze(); return c; }

    // ---- 保存ステータス通知 + 「フォルダを開く」 ----

    /// <summary>保存結果と「背景写真の読み込み失敗」メッセージが同じ TextBlock を
    /// 共有(色分けを揃えるため)。成功時はチェックのフェードイン + 8秒で自動消去
    /// (失敗時は消さない)。「フォルダを開く」は通知が出ている間だけ表示。</summary>
    private DispatcherTimer? _compositeSaveStatusClearTimer;

    private void ShowCompositeSaveStatus(string text, bool success)
    {
        _compositeSaveStatusClearTimer?.Stop();
        CompositeSaveStatusText.Text = text;
        CompositeSaveStatusText.Foreground = (Brush)FindResource(success ? "SuccessBrush" : "AccentDarkBrush");
        OpenSavedFolderButton.Visibility = success && _lastSavedCompositePath is not null
            ? Visibility.Visible : Visibility.Collapsed;

        if (!success)
        {
            CompositeSaveCheckmark.Visibility = Visibility.Collapsed;
            return;
        }

        CompositeSaveCheckmark.Visibility = Visibility.Visible;
        CompositeSaveCheckmark.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250)));

        _compositeSaveStatusClearTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _compositeSaveStatusClearTimer.Tick -= CompositeSaveStatusClearTimer_Tick;
        _compositeSaveStatusClearTimer.Tick += CompositeSaveStatusClearTimer_Tick;
        _compositeSaveStatusClearTimer.Start();
    }

    private void CompositeSaveStatusClearTimer_Tick(object? sender, EventArgs e)
    {
        // 通知が消えたら「フォルダを開く」も一緒に消す(通知が出ている間だけ表示)。
        _compositeSaveStatusClearTimer!.Stop();
        ClearCompositeSaveStatus();
    }

    private void ClearCompositeSaveStatus()
    {
        _compositeSaveStatusClearTimer?.Stop();
        CompositeSaveStatusText.Text = "";
        CompositeSaveCheckmark.Visibility = Visibility.Collapsed;
        OpenSavedFolderButton.Visibility = Visibility.Collapsed;
    }

    private string? _lastSavedCompositePath;

    private void OpenSavedFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastSavedCompositePath is not { } p) return;
        try
        {
            if (File.Exists(p))
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{p}\"");
            else if (Path.GetDirectoryName(p) is { } dir && Directory.Exists(dir))
                System.Diagnostics.Process.Start("explorer.exe", $"\"{dir}\"");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            // エクスプローラーが開けなくても致命的ではない。
        }
    }
}
