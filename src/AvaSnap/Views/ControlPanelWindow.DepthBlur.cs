using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AvaSnap.Services;

namespace AvaSnap.Views;

// ---- 被写界深度(深度依存ぼかし): Depth Anything V2 Small で合成結果から相対深度を
//      推定し、ピント面から外れた画素をピラミッド補間でぼかす。深度マップは合成の
//      スナップショット。一度計算した後は、合成に影響する変更が入ると操作が
//      落ち着いた頃に自動で再計算する(ScheduleDepthAutoRecompute)。「深度を計算」
//      ボタンは即時実行の手動トリガーとして残す。初回の計算(とモデルDL)は手動/
//      有効化時のみ。深度マップは .avasnap には保存せず、有効なプロジェクトを
//      開いた直後に1回だけ計算する。 ----
public partial class ControlPanelWindow
{
    /// <summary>合成が変わるたびに増える世代番号。推定の実行中に更に合成が変わったかを
    /// 判定して、取りこぼしを防ぐのに使う(<see cref="ComputeDepthMapAsync"/>)。</summary>
    private int _depthStaleGeneration;

    /// <summary>深度推定の入力。被写界深度をかける直前・前面デカールを載せる前・切り抜き前の
    /// 合成で、ぼかしをかける画像と同じ範囲を指す(切り抜き後の画像で推定すると、深度が
    /// 切り抜き前の画像へ引き伸ばされて位置がずれる)。有効中だけ保持する。</summary>
    private (WriteableBitmap Image, AvatarAlpha? Avatar, int Generation)? _depthInput;
    private System.Windows.Threading.DispatcherTimer? _depthAutoRecomputeTimer;
    private static readonly TimeSpan DepthAutoRecomputeDelay = TimeSpan.FromMilliseconds(1200);

    /// <summary>合成に影響する変更が入ったら、キャッシュ済み深度マップを「古い」印にし、
    /// 自動再計算を(遅延で)予約する。</summary>
    private void MarkDepthMapStale()
    {
        _depthStaleGeneration++;
        if (_depthMap is null || _depthMapStale)
        {
            ScheduleDepthAutoRecompute(); // 既に stale でも、落ち着いたら拾えるよう予約を延長
            return;
        }
        _depthMapStale = true;
        RefreshDepthBlurUi();
        ScheduleDepthAutoRecompute();
    }

    /// <summary>深度マップが古くなったとき、操作が落ち着いた頃に自動で再計算する。
    /// 変更のたびにタイマーをリセットし、ドラッグ中・計算中は先送りする。初回計算前
    /// (<see cref="_depthMap"/> が null)や無効時は何もしない ── 初回のモデルDLを
    /// 勝手に走らせない。</summary>
    private void ScheduleDepthAutoRecompute()
    {
        if (!_depthBlurEnabled || _depthMap is null) return;
        _depthAutoRecomputeTimer ??= new System.Windows.Threading.DispatcherTimer();
        _depthAutoRecomputeTimer.Interval = DepthAutoRecomputeDelay;
        _depthAutoRecomputeTimer.Stop();
        _depthAutoRecomputeTimer.Tick -= OnDepthAutoRecomputeTick;
        _depthAutoRecomputeTimer.Tick += OnDepthAutoRecomputeTick;
        _depthAutoRecomputeTimer.Start();
    }

    private void OnDepthAutoRecomputeTick(object? sender, EventArgs e)
    {
        // まだ操作中なら次の窓へ先送り。
        if (_isCompositeDragging || _depthComputing)
        {
            _depthAutoRecomputeTimer?.Stop();
            _depthAutoRecomputeTimer?.Start();
            return;
        }
        _depthAutoRecomputeTimer?.Stop();
        if (_depthMapStale && _depthBlurEnabled && _depthMap is not null)
            _ = ComputeDepthMapAsync(auto: true);
    }

    /// <summary>レンダーされた合成 <paramref name="composite"/> に、キャッシュ済み深度で
    /// 被写界深度ぼかしを適用する(レンダー用 Task スレッドから呼ばれる)。無効/未計算なら素通し。</summary>
    private WriteableBitmap ApplyDepthBlurToComposite(WriteableBitmap composite, double renderScale, AvatarAlpha? avatar)
    {
        if (!_depthBlurEnabled || _depthMap is not { } dm) return composite;

        int w = composite.PixelWidth, h = composite.PixelHeight;
        if (w <= 0 || h <= 0) return composite;

        if (_depthStrength <= 0 || _depthMaxRadius <= 0) return composite;

        int stride = w * 4;
        var pixels = new byte[stride * h];
        composite.CopyPixels(pixels, stride, 0);

        // 半径は作業解像度(長辺 WorkLongEdge まで)のピクセル。縮小プレビューでも作業解像度は
        // あまり下がらないので、renderScale をそのまま掛けるとドラッグ中だけボケが弱くなる。
        double longEdge = Math.Max(w, h);
        double fullLongEdge = longEdge / Math.Clamp(renderScale, 0.05, 1.0);
        double radius = Math.Max(1, _depthMaxRadius
            * Math.Min(longEdge, GpuDepthBlur.WorkLongEdge) / Math.Min(fullLongEdge, GpuDepthBlur.WorkLongEdge));
        if (!GpuDepthBlur.TryApply(pixels, stride, w, h, dm, _depthFocus, _depthStrength, radius, avatar))
            return composite;

        var result = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        result.WritePixels(new Int32Rect(0, 0, w, h), pixels, stride, 0);
        result.Freeze();
        return result;
    }

    /// <summary>仕上げの済んだ合成に、被写界深度と、アバターより手前のデカールを加える。
    /// 被写界深度をかけるデカールとかけないデカールが混ざっているときだけ、
    /// 「かけるデカールだけの絵」をぼかしてから、かけないデカールをくっきり戻す。
    ///   A = ぼかした絵、C = ぼかす前の同じ絵、B = 全デカールを載せたぼかす前の絵、
    ///   d = かけないデカールが見えている割合 として、B + (1 - d)(A - C)。
    /// d = 1 なら B(くっきり)、d = 0 なら A になり、半透明のデカール越しの背景はぼけたまま。
    /// 色調や粒子などの仕上げは B に入っているので、デカールだけ浮くことがない。
    /// <paramref name="grade"/> は、アバターの後ろのデカールを載せた写真から仕上げ済みの合成を作る。
    /// 戻り値の Source は深度推定の入力(かけないデカールは写っていない)。</summary>
    private (WriteableBitmap Result, WriteableBitmap Source) ComposeWithDepthBlur(
        Func<ImageAdjustment.PixelBuffer, double, WriteableBitmap> grade, ImageAdjustment.PixelBuffer photo, double photoBlur,
        List<DecalRenderEntry> behind, List<DecalRenderEntry> front, bool depthBlurOn, double scale, AvatarAlpha? avatar)
    {
        bool sharpBehind = depthBlurOn && behind.Any(d => !d.DepthBlur);
        bool softFront = depthBlurOn && front.Any(d => d.DepthBlur);
        if (!sharpBehind && !softFront)
        {
            var source = grade(ApplyBehindAvatarDecals(photo, behind, scale, photoBlur, scale), EffectivePhotoBlurAmount(photoBlur, behind));
            return (ApplyInFrontOfAvatarDecals(ApplyDepthBlurToComposite(source, scale, avatar), front, scale), source);
        }

        if (sharpBehind && photoBlur > 0)
        {
            // 背景ぼかしは先に1回だけ済ませる(2枚の絵でぼけ方がわずかでも違うと差が輪郭に出る)。
            photo = photo with { Pixels = (byte[])photo.Pixels.Clone() };
            ImageAdjustment.ApplyPhotoBlurInPlace(photo, photoBlur, scale);
            photoBlur = 0;
        }
        WriteableBitmap Graded(List<DecalRenderEntry> decals) =>
            grade(ApplyBehindAvatarDecals(photo, decals, scale, photoBlur, scale), EffectivePhotoBlurAmount(photoBlur, decals));

        var softSource = Graded(behind.Where(d => d.DepthBlur).ToList());
        var all = ApplyInFrontOfAvatarDecals(sharpBehind ? Graded(behind) : softSource, front, scale);
        var before = ApplyInFrontOfAvatarDecals(softSource, front.Where(d => d.DepthBlur).ToList(), scale);
        var blurred = ApplyDepthBlurToComposite(before, scale, avatar);
        if (ReferenceEquals(blurred, before)) return (all, softSource); // 深度が未計算、または強さ 0

        int w = all.PixelWidth, h = all.PixelHeight, stride = w * 4;
        byte[] Read(WriteableBitmap image)
        {
            var px = new byte[stride * h];
            image.CopyPixels(px, stride, 0);
            return px;
        }
        byte[] a = Read(blurred), b = Read(all), c = Read(before);
        var sharp = SharpDecalCoverage(behind, front, w, h, scale, avatar);
        System.Threading.Tasks.Parallel.For(0, h, y =>
        {
            for (int i = y * stride, end = i + stride; i < end; i += 4)
            {
                int soft = 255 - sharp[i + 3];
                for (int ch = 0; ch < 3; ch++)
                    b[i + ch] = (byte)Math.Clamp(b[i + ch] + (int)Math.Round((a[i + ch] - c[i + ch]) * soft / 255.0), 0, 255);
            }
        });
        var result = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        result.WritePixels(new Int32Rect(0, 0, w, h), b, stride, 0);
        result.Freeze();
        return (result, softSource);
    }

    /// <summary>被写界深度をかけないデカールが見えている割合(アルファ)。上に重なった
    /// アバターや、かけるデカールの分は減らす。</summary>
    private static byte[] SharpDecalCoverage(List<DecalRenderEntry> behind, List<DecalRenderEntry> front, int w, int h, double scale, AvatarAlpha? avatar)
    {
        int stride = w * 4;
        var cover = new ImageAdjustment.PixelBuffer(new byte[stride * h], w, h, stride);
        bool any = false;
        void Add(List<DecalRenderEntry> decals)
        {
            foreach (var decal in decals)
            {
                if (!decal.DepthBlur) { DrawDecal(cover, decal, scale); any = true; }
                else if (any)
                {
                    var over = new ImageAdjustment.PixelBuffer(new byte[stride * h], w, h, stride);
                    DrawDecal(over, decal, scale);
                    System.Threading.Tasks.Parallel.For(0, h, y =>
                    {
                        for (int i = y * stride + 3; i < (y + 1) * stride; i += 4)
                            if (over.Pixels[i] > 0) cover.Pixels[i] = (byte)(cover.Pixels[i] * (255 - over.Pixels[i]) / 255);
                    });
                }
            }
        }
        Add(behind);
        if (any && avatar is { } av)
        {
            System.Threading.Tasks.Parallel.For(Math.Max(0, av.Top), Math.Max(0, Math.Min(h, av.Top + av.Height)), y =>
            {
                for (int x = Math.Max(0, av.Left); x < Math.Min(w, av.Left + av.Width); x++)
                {
                    int alpha = av.Pixels[(y - av.Top) * av.Stride + (x - av.Left) * 4 + 3], i = y * stride + x * 4 + 3;
                    cover.Pixels[i] = (byte)(cover.Pixels[i] * (255 - alpha) / 255);
                }
            });
        }
        Add(front);
        return cover.Pixels;
    }

    /// <summary>プレビューに出ている範囲を深度マップ上の割合(0..1)で返す。深度マップは
    /// 常に切り抜き前の写真全体を覆うので、切り抜き表示中はその一部になる。</summary>
    private (double U, double V, double W, double H) DepthViewRect()
    {
        if (PreviewShowsUncropped || _photoPixelBuffer is not { } photo) return (0, 0, 1, 1);
        var crop = GetCanvasCropRect(photo.Width, photo.Height);
        return (crop.Left / photo.Width, crop.Top / photo.Height, crop.Width / photo.Width, crop.Height / photo.Height);
    }

    /// <summary>プレビュー画像上の位置(0..1)の深度。</summary>
    private double SampleDepthAtPreview(DepthMap dm, double u, double v)
    {
        var view = DepthViewRect();
        int dx = Math.Clamp((int)((view.U + Math.Clamp(u, 0, 1) * view.W) * dm.Width), 0, dm.Width - 1);
        int dy = Math.Clamp((int)((view.V + Math.Clamp(v, 0, 1) * view.H) * dm.Height), 0, dm.Height - 1);
        return dm.Data[dy * dm.Width + dx];
    }

    private static WriteableBitmap DepthMapVisualization(DepthMap dm, int w, int h, (double U, double V, double W, double H) view)
    {
        var gray = new byte[dm.Width * dm.Height];
        for (int i = 0; i < gray.Length; i++) gray[i] = (byte)Math.Clamp(dm.Data[i] * 255f, 0, 255);
        var small = BitmapSource.Create(dm.Width, dm.Height, 96, 96, PixelFormats.Gray8, null, gray, dm.Width);
        double fullW = w / view.W, fullH = h / view.H;
        // +1: 端数の丸めで切り出し幅が足りなくならないための余白。
        var scaled = new TransformedBitmap(small, new ScaleTransform((fullW + 1) / dm.Width, (fullH + 1) / dm.Height));
        int left = Math.Clamp((int)Math.Round(view.U * fullW), 0, Math.Max(0, scaled.PixelWidth - w));
        int top = Math.Clamp((int)Math.Round(view.V * fullH), 0, Math.Max(0, scaled.PixelHeight - h));
        var visible = new CroppedBitmap(scaled, new Int32Rect(left, top,
            Math.Min(w, scaled.PixelWidth), Math.Min(h, scaled.PixelHeight)));
        var bgra = new FormatConvertedBitmap(visible, PixelFormats.Bgra32, null, 0);
        var wb = new WriteableBitmap(bgra);
        wb.Freeze();
        return wb;
    }

    /// <summary>表示専用オーバーレイ(保存には乗らない): 深度マップ表示、または
    /// ピント範囲ハイライト。<see cref="_depthFocusPreview"/> がある間(フォーカス選択中の
    /// カーソル位置)はその深度を基準にする。</summary>
    private WriteableBitmap ApplyDepthDisplayOverlay(WriteableBitmap composite)
    {
        if (!_depthBlurEnabled || _depthMap is not { } dm) return composite;
        int w = composite.PixelWidth, h = composite.PixelHeight;
        if (w <= 0 || h <= 0) return composite;

        if (_depthShowMap) return DepthMapVisualization(dm, w, h, DepthViewRect());

        if (_colorPickTarget != ColorPickTarget.DepthFocus) return composite;

        return FocusAssistOverlay(composite, dm, _depthFocusPreview ?? _depthFocus, _depthStrength, DepthViewRect());
    }

    /// <summary>フォーカス選択の補助表示: 実際のボケ量(CoC = |深度 − ピント| × 傾き、
    /// ぼかしシェーダと同じ slope = 強さ/20)に比例して連続的に暗くする ── バンドの
    /// しきい値が無いので境界線が出ず、見た目がそのままボケの効き方になる。
    /// 深度マップは拡大由来のジャギを消すため軽くぼかしてから使う。表示専用・縮小コピー。</summary>
    private static WriteableBitmap FocusAssistOverlay(WriteableBitmap src, DepthMap dm, double focus, double strength,
        (double U, double V, double W, double H) view)
    {
        const int cap = 1400;
        BitmapSource s = src;
        if (Math.Max(src.PixelWidth, src.PixelHeight) > cap)
        {
            double k = cap / (double)Math.Max(src.PixelWidth, src.PixelHeight);
            s = new TransformedBitmap(src, new ScaleTransform(k, k));
        }
        int w = s.PixelWidth, h = s.PixelHeight, stride = w * 4;
        var px = new byte[stride * h];
        s.CopyPixels(px, stride, 0);

        float[] depth = BlurDepthMap(dm);
        double slope = Math.Max(strength, 1.0) / 20.0;
        const double minBright = 0.28; // 最もボケる所の明るさ

        for (int y = 0; y < h; y++)
        {
            double fv = (view.V + (h <= 1 ? 0 : (double)y / (h - 1)) * view.H) * (dm.Height - 1);
            int y0 = (int)fv, y1 = Math.Min(y0 + 1, dm.Height - 1);
            double ty = fv - y0;
            for (int x = 0; x < w; x++)
            {
                double fu = (view.U + (w <= 1 ? 0 : (double)x / (w - 1)) * view.W) * (dm.Width - 1);
                int x0 = (int)fu, x1 = Math.Min(x0 + 1, dm.Width - 1);
                double tx = fu - x0;
                double top = depth[y0 * dm.Width + x0] + (depth[y0 * dm.Width + x1] - depth[y0 * dm.Width + x0]) * tx;
                double bot = depth[y1 * dm.Width + x0] + (depth[y1 * dm.Width + x1] - depth[y1 * dm.Width + x0]) * tx;
                double d = top + (bot - top) * ty;

                double coc = Math.Clamp(Math.Abs(d - focus) * slope, 0, 1);
                double bright = 1.0 - (1.0 - minBright) * coc;
                int i = y * stride + x * 4;
                px[i] = (byte)(px[i] * bright);
                px[i + 1] = (byte)(px[i + 1] * bright);
                px[i + 2] = (byte)(px[i + 2] * bright);
            }
        }
        var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, w, h), px, stride, 0);
        wb.Freeze();
        return wb;
    }

    /// <summary>低解像の深度マップを 3x3 ボックスで2回ぼかす(拡大時の段差軽減)。</summary>
    private static float[] BlurDepthMap(DepthMap dm)
    {
        int w = dm.Width, h = dm.Height;
        var a = (float[])dm.Data.Clone();
        var b = new float[a.Length];
        for (int pass = 0; pass < 2; pass++)
        {
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float sum = 0; int n = 0;
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int xx = x + dx, yy = y + dy;
                    if (xx < 0 || yy < 0 || xx >= w || yy >= h) continue;
                    sum += a[yy * w + xx]; n++;
                }
                b[y * w + x] = sum / n;
            }
            (a, b) = (b, a);
        }
        return a;
    }

    /// <summary>フル再合成せず、<see cref="_lastComposite"/> に表示オーバーレイだけ
    /// かけ直してプレビューへ反映する(フォーカス選択中のカーソル追従用)。</summary>
    private void RefreshDepthOverlayOnly()
    {
        if (_lastComposite is not { } clean) { ScheduleCompositeRender(); return; }
        UpdateComparisonPreview(ApplyDepthDisplayOverlay(clean), _lastBeforeComposite);
    }

    /// <summary>現在の合成結果から深度マップを計算してキャッシュする。入力は通常レンダーが
    /// 残した <see cref="_depthInput"/> なので、計算中もプレビューのぼかしは消えない。
    /// <paramref name="auto"/> が true のときは成功時の通知トーストを出さない
    /// (編集中に繰り返し走るため)。</summary>
    public async Task ComputeDepthMapAsync(bool auto = false)
    {
        if (_depthComputing || _photoPixelBuffer is null) return;
        _depthComputing = true;
        RefreshDepthBlurUi();
        try
        {
            _depthEstimator ??= new DepthEstimator();
            if (!_depthEstimator.TryInitialize(out var err))
            {
                if (!DepthModel.IsAvailable())
                {
                    ShowCompositeSaveStatus("深度モデルをダウンロード中… 0%", success: true);
                    var progress = new Progress<double>(p =>
                        ShowCompositeSaveStatus($"深度モデルをダウンロード中… {p * 100:F0}%", success: true));
                    bool ok = await DepthModel.DownloadAsync(progress);
                    if (!ok || !_depthEstimator.TryInitialize(out err))
                    {
                        ShowCompositeSaveStatus("深度モデルを取得できませんでした。", success: false);
                        return;
                    }
                }
                else
                {
                    ShowCompositeSaveStatus(err ?? "深度エンジンを初期化できませんでした。", success: false);
                    return;
                }
            }

            // 最新の合成が反映されるまでレンダーする(途中で別のレンダーに置き換わると
            // 入力が更新されないので数回まで)。
            for (int i = 0; i < 3 && _depthInput?.Generation != _depthStaleGeneration; i++)
                await RenderCompositePreview();

            if (_depthInput is not { } input)
            {
                ShowCompositeSaveStatus("合成結果を取得できませんでした。", success: false);
                return;
            }

            int w = input.Image.PixelWidth, h = input.Image.PixelHeight;
            var pixels = new byte[w * 4 * h];
            input.Image.CopyPixels(pixels, w * 4, 0);
            bool hp = _depthHighPrecision;

            // ここで撮った合成に対する推定。以降に合成が変わったら結果は古い。
            int genAtCapture = input.Generation;
            var map = await Task.Run(() =>
            {
                var estimated = _depthEstimator!.Estimate(pixels, w, h, hp);
                return input.Avatar is { } avatar ? estimated?.SplitByAvatar(avatar, w, h) : estimated;
            });
            if (map is null)
            {
                ShowCompositeSaveStatus("深度の推定に失敗しました。", success: false);
                return;
            }

            _depthMap = map;
            if (_depthStaleGeneration == genAtCapture)
            {
                _depthMapStale = false;
            }
            else
            {
                // 推定中に合成が変わった ── 古いままにして、落ち着いたら再計算。
                _depthMapStale = true;
                ScheduleDepthAutoRecompute();
            }
            if (!auto)
                ShowCompositeSaveStatus($"深度を計算しました({(_depthEstimator!.UsingGpu ? "GPU" : "CPU")})。", success: true);
            DepthRerender(); // 合成は変えていないので stale にしない
        }
        finally
        {
            _depthComputing = false;
            RefreshDepthBlurUi();
        }
    }

    private void DisposeDepthEstimator()
    {
        _depthEstimator?.Dispose();
        _depthEstimator = null;
        _depthMap = null;
    }

    protected override void OnClosed(EventArgs e)
    {
        DisposeDepthEstimator();
        base.OnClosed(e);
    }

    // ---- UI ----

    private bool _suppressDepthStale;
    private bool _depthShowMap;
    /// <summary>フォーカス選択モード中、カーソル下の深度(ライブのハイライト基準)。null で未ホバー。</summary>
    private double? _depthFocusPreview;

    /// <summary>被写界深度カードのボタン文言・状態表示・スライダー値を同期する。</summary>
    private void RefreshDepthBlurUi()
    {
        _suppressEventsDepth++;
        DepthBlurEnableButtonText.Text = _depthBlurEnabled ? "オン" : "オフ";
        DepthBlurBody.IsEnabled = _depthBlurEnabled;
        UpdateDecalDepthRow();
        DepthBlurBody.Opacity = _depthBlurEnabled ? 1.0 : 0.5;
        DepthComputeButton.IsEnabled = !_depthComputing && _photoPixelBuffer is not null;
        DepthModelNoticeText.Visibility = (!_depthComputing && !DepthModel.IsAvailable())
            ? Visibility.Visible : Visibility.Collapsed;
        DepthHighPrecisionButtonText.Text = _depthHighPrecision ? "高精度: オン" : "高精度: オフ";
        DepthShowMapButtonText.Text = _depthShowMap ? "深度マップを表示: オン" : "深度マップを表示: オフ";

        if (_colorPickTarget == ColorPickTarget.DepthFocus)
        {
            DepthStatusText.Text = "プレビューでピントを合わせたい場所をクリックしてください（Esc で中止）";
            DepthStatusText.Foreground = (Brush)FindResource("AccentDarkBrush");
            DepthStatusText.FontWeight = FontWeights.SemiBold;
        }
        else if (_depthMapStale && !_depthComputing && _depthMap is not null)
        {
            DepthStatusText.Text = "⚠ 再計算が必要(合成が変わりました)";
            DepthStatusText.Foreground = (Brush)FindResource("AccentDarkBrush");
            DepthStatusText.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            DepthStatusText.Text = _depthComputing ? "計算中…"
                : _depthMap is null ? "未計算"
                : "計算済み";
            DepthStatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
            DepthStatusText.FontWeight = FontWeights.Normal;
        }

        DepthFocusSlider.Value = _depthFocus * 100;
        DepthFocusBox.Text = (_depthFocus * 100).ToString("F0", CultureInfo.InvariantCulture);
        DepthStrengthSlider.Value = _depthStrength;
        DepthStrengthBox.Text = _depthStrength.ToString("F0", CultureInfo.InvariantCulture);
        DepthRadiusSlider.Value = _depthMaxRadius;
        DepthRadiusBox.Text = _depthMaxRadius.ToString("F0", CultureInfo.InvariantCulture);
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
    }

    private async void DepthBlurEnableButton_Click(object sender, RoutedEventArgs e)
    {
        _undo.BeginChange(); // オン/オフを1 Undo ステップに
        _depthBlurEnabled = !_depthBlurEnabled;
        _undo.CommitChange();
        RefreshDepthBlurUi();

        if (!_depthBlurEnabled)
        {
            _depthInput = null;
            if (_colorPickTarget == ColorPickTarget.DepthFocus)
                BeginColorPick(ColorPickTarget.DepthFocus); // 同じ対象で呼ぶと解除される
            DepthRerender();
            return;
        }

        if ((_depthMap is null || _depthMapStale) && _photoPixelBuffer is not null)
            await ComputeDepthMapAsync();
        else
            DepthRerender();

        // オンにした直後、続けてピント位置を指定できるよう自動でピック待ちにする
        // (「ピント自動補正」を押したのと同じ状態)。深度が用意できたときだけ。
        if (_depthBlurEnabled && _depthMap is not null && _colorPickTarget != ColorPickTarget.DepthFocus)
            BeginColorPick(ColorPickTarget.DepthFocus);
    }

    private void DepthComputeButton_Click(object sender, RoutedEventArgs e) => _ = ComputeDepthMapAsync();

    private void DepthFocusPickButton_Click(object sender, RoutedEventArgs e) => BeginColorPick(ColorPickTarget.DepthFocus);

    private void DepthHighPrecisionButton_Click(object sender, RoutedEventArgs e)
    {
        _undo.BeginChange();
        _depthHighPrecision = !_depthHighPrecision;
        _undo.CommitChange();
        if (_depthMap is not null) _depthMapStale = true; // 精度変更は再計算が要る
        RefreshDepthBlurUi();
        ScheduleDepthAutoRecompute();
    }

    private void DepthShowMapButton_Click(object sender, RoutedEventArgs e)
    {
        _depthShowMap = !_depthShowMap;
        RefreshDepthBlurUi();
        DepthRerender();
    }

    private void DepthFocusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        double rounded = Math.Round(DepthFocusSlider.Value);
        _suppressEventsDepth++;
        DepthFocusBox.Text = rounded.ToString("F0", CultureInfo.InvariantCulture);
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        SetDepthFocus(rounded / 100.0);
    }

    private void DepthFocusBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (!TryParse(DepthFocusBox.Text, out var v)) return;
        SetDepthFocus(Math.Clamp(v, 0, 100) / 100.0);
    }

    private void SetDepthFocus(double focus01)
    {
        if (Math.Abs(focus01 - _depthFocus) < 1e-6) return;
        _depthFocus = Math.Clamp(focus01, 0, 1);
        DepthRerender();
    }

    private void DepthStrengthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        double rounded = Math.Round(DepthStrengthSlider.Value);
        _suppressEventsDepth++;
        DepthStrengthBox.Text = rounded.ToString("F0", CultureInfo.InvariantCulture);
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        if (rounded == _depthStrength) return;
        _depthStrength = rounded;
        DepthRerender();
    }

    private void DepthStrengthBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (!TryParse(DepthStrengthBox.Text, out var v) || v < 0) return;
        _depthStrength = v;
        _suppressEventsDepth++;
        DepthStrengthSlider.Value = Math.Clamp(v, 0, 100);
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        DepthRerender();
    }

    private void DepthRadiusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        double rounded = Math.Round(DepthRadiusSlider.Value);
        _suppressEventsDepth++;
        DepthRadiusBox.Text = rounded.ToString("F0", CultureInfo.InvariantCulture);
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        if (rounded == _depthMaxRadius) return;
        _depthMaxRadius = rounded;
        DepthRerender();
    }

    private void DepthRadiusBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (!TryParse(DepthRadiusBox.Text, out var v) || v < 1) return;
        _depthMaxRadius = v;
        _suppressEventsDepth++;
        DepthRadiusSlider.Value = Math.Clamp(v, 2, 30);
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        DepthRerender();
    }

    /// <summary>被写界深度パラメータだけの変更で再レンダー。合成自体は変わらないので
    /// 深度マップを「古い」にはしない。</summary>
    private void DepthRerender()
    {
        _suppressDepthStale = true;
        try { ScheduleCompositeRender(); }
        finally { _suppressDepthStale = false; }
    }
}
