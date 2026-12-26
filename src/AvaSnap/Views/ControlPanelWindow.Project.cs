using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AvaSnap.Services;

namespace AvaSnap.Views;

// ---- プロジェクト保存: レタッチモードの作業状態を1つの .avasnap(JSON)へ書き出す。
//      画像はパス参照のみ。手動「保存」は無く、編集のたびに現在のプロジェクトへ
//      デバウンス自動保存し、モードを離れる時・終了時にも確定する。「新規プロジェクト」で
//      日時名の新ファイルへ切り替え(過去ファイルはディスクに残る)。起動時は常に新規。 ----
public partial class ControlPanelWindow
{
    private string _currentProjectPath = ProjectService.NewProjectPath();
    private bool _projectDirty;
    private bool _projectSaveFailed; // 直前の自動保存に失敗し、再試行中か
    private static readonly TimeSpan ProjectSaveDelay = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan ProjectSaveRetryDelay = TimeSpan.FromSeconds(10);
    private DispatcherTimer? _projectSaveTimer;
    private CompositeSnapshot? _pristineComposite; // 起動直後の既定値。新規プロジェクトのリセットに使う

    private const int ProjectRetentionDays = 90;
    private const int RecentProjectsShown = 10;

    private void InitProjectAutoSave()
    {
        _pristineComposite = CaptureCompositeSnapshot();
        _projectSaveTimer = new DispatcherTimer { Interval = ProjectSaveDelay };
        _projectSaveTimer.Tick += (_, _) => SaveCurrentProject();
        UpdateProjectNameUi();

        // 古いプロジェクトの整理と取り残し .tmp の掃除はディスク I/O + シェル操作なので
        // ウィンドウ生成を止めないようバックグラウンドで。終わったらホーム一覧を更新。
        _ = Task.Run(() =>
        {
            ProjectService.PruneOlderThan(ProjectRetentionDays);
            ProjectService.SweepOrphanTempFiles();
        }).ContinueWith(_ => Dispatcher.BeginInvoke(() =>
        {
            if (HomePanel.Visibility == Visibility.Visible) RefreshRecentProjectsUi();
        }));
    }

    /// <summary>編集が起きたことを記録し、自動保存を(デバウンスして)予約する。
    /// レタッチモードを実際に開いている間のみ ── 起動時やモード外の初期化イベントで
    /// 空プロジェクトが保存されるのを防ぐ。</summary>
    private void MarkProjectDirty()
    {
        if (_projectSaveTimer is null || CompositePanel.Visibility != Visibility.Visible) return;
        _projectDirty = true;
        _projectSaveTimer.Stop();
        _projectSaveTimer.Start();
    }

    /// <summary>背景写真かアバター画像のどちらかがあるか。どちらも無いプロジェクトは
    /// ファイルを作らない(自動保存をスキップする)。</summary>
    private bool HasProjectContent => _photoPixelBuffer is not null || !string.IsNullOrEmpty(_state.ImagePath);

    /// <summary>保留中の変更を現在のプロジェクトファイルへ確定する。画像が1つも
    /// 無ければ書き出さない。書き出せなければ false を返し、知らせたうえで再試行を続ける。</summary>
    public bool SaveCurrentProject()
    {
        _projectSaveTimer?.Stop();
        if (!_projectDirty) return true;
        if (!HasProjectContent)
        {
            _projectDirty = false;
            return true;
        }
        if (ProjectService.Save(BuildProjectDto(), _currentProjectPath))
        {
            _projectDirty = false;
            if (_projectSaveFailed)
            {
                _projectSaveFailed = false;
                if (_projectSaveTimer is not null) _projectSaveTimer.Interval = ProjectSaveDelay;
                ShowCompositeSaveStatus("編集内容を自動保存しました。", success: true);
            }
            return true;
        }

        _projectSaveFailed = true;
        ShowCompositeSaveStatus("編集内容を自動保存できません。空き容量を確認してください(再試行中)。", success: false);
        if (_projectSaveTimer is not null)
        {
            _projectSaveTimer.Interval = ProjectSaveRetryDelay;
            _projectSaveTimer.Start();
        }
        return false;
    }

    /// <summary>別のプロジェクトへ移る前に現在のを確定する。保存できないときは、
    /// 編集内容を捨てて移るかを確認する。移ってよければ true。</summary>
    private bool TryLeaveCurrentProject()
    {
        if (SaveCurrentProject()) return true;
        if (MessageBox.Show(this, "今の編集内容を保存できませんでした。\n保存せずに移動しますか?",
                "AvaSnap", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return false;
        _projectSaveTimer?.Stop();
        if (_projectSaveTimer is not null) _projectSaveTimer.Interval = ProjectSaveDelay;
        _projectDirty = _projectSaveFailed = false;
        return true;
    }

    // ---- 見つからなかった画像の記録。外付けドライブを外している等で一時的に読めないだけ
    //      かもしれないので、次の自動保存でパスを消さずに書き戻す。別の画像に替えたら忘れる。 ----
    private string? _missingPhotoPath, _missingAvatarPath;
    private readonly List<(int Index, DecalDto Decal)> _missingDecals = new();

    /// <summary>アバターマーカー以外のデカールを全て外す(見つからなかった分の記録も)。</summary>
    private void ClearDecalLayers()
    {
        _decalLayerOrder.RemoveAll(l => l is not null);
        _missingDecals.Clear();
    }

    // 埋め込みプレビューは高頻度の自動保存のたびに再エンコードすると重いので、
    // 10 秒ごとに1回だけ作り直してキャッシュを使い回す(サムネイルなので多少古くても可)。
    private string? _previewCacheB64;
    private DateTime _previewCacheUtc = DateTime.MinValue;
    private static readonly TimeSpan PreviewMaxAge = TimeSpan.FromSeconds(10);

    private void InvalidatePreviewCache()
    {
        _previewCacheB64 = null;
        _previewCacheUtc = DateTime.MinValue;
    }

    /// <summary>埋め込み用プレビューを Base64 で返す。10 秒以内の再要求はキャッシュを返す。
    /// 合成結果がまだ無い間は直近のキャッシュ(無ければ <c>null</c>)。</summary>
    private string? BuildProjectPreviewBase64()
    {
        if (_previewCacheB64 is not null && DateTime.UtcNow - _previewCacheUtc < PreviewMaxAge)
            return _previewCacheB64;
        if (BuildProjectPreviewJpeg() is not { } jpeg)
            return _previewCacheB64;
        _previewCacheB64 = Convert.ToBase64String(jpeg);
        _previewCacheUtc = DateTime.UtcNow;
        return _previewCacheB64;
    }

    /// <summary>ホーム一覧カード用の小さなプレビューを JPEG バイト列で返す(埋め込み用)。
    /// 合成結果がまだ無ければ <c>null</c>。</summary>
    private byte[]? BuildProjectPreviewJpeg()
    {
        if (CurrentOutputImage() is not { PixelWidth: > 0, PixelHeight: > 0 } src) return null;
        try
        {
            const int targetW = 320;
            double sc = Math.Min(1.0, targetW / (double)src.PixelWidth);
            BitmapSource scaled = sc < 1.0 ? new TransformedBitmap(src, new ScaleTransform(sc, sc)) : src;
            var enc = new JpegBitmapEncoder { QualityLevel = 72 };
            enc.Frames.Add(BitmapFrame.Create(scaled));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>ホームの一覧からプロジェクトを開く。現在のプロジェクトは先に自動保存。</summary>
    public void OpenProject(string path)
    {
        if (string.Equals(path, _currentProjectPath, StringComparison.OrdinalIgnoreCase))
        {
            ShowComposite();
            return;
        }
        if (!TryLeaveCurrentProject()) return;
        if (ProjectService.Load(path) is not { } dto)
        {
            FlashRecentProjectsNote("プロジェクトを開けませんでした。");
            RefreshRecentProjectsUi();
            return;
        }
        ProjectService.MarkOpened(path);
        _currentProjectPath = path;
        InvalidatePreviewCache(); // 別プロジェクトのサムネイルを埋め込まないように
        ApplyProjectDto(dto);
        UpdateProjectNameUi();
        ShowComposite();
        _projectDirty = false; // 開いた直後は未変更(ShowComposite のレンダーで付いた分を消す)

        // 深度マップは保存されないので、被写界深度が有効なプロジェクトを開いたら
        // 1回だけ自動計算する(手動で「深度を計算」を押さなくてもぼかしが出る)。
        if (_depthBlurEnabled && _depthMap is null && _photoPixelBuffer is not null)
            _ = ComputeDepthMapAsync();
    }

    private void NewProjectButton_Click(object sender, RoutedEventArgs e) => StartNewProject();

    /// <summary>現在のプロジェクトを確定し、新しい空プロジェクトへ切り替える
    /// (確認ダイアログは無し)。ホームの「新規プロジェクトで開く」と
    /// レタッチモードの「新規プロジェクト」ボタンの共通処理。</summary>
    private void StartNewProject()
    {
        if (!TryLeaveCurrentProject()) return; // 現在のを確定してから
        _currentProjectPath = ProjectService.NewProjectPath();
        InvalidatePreviewCache();
        ClearRetouchState();
        _projectDirty = false;      // 画像を読み込むまではファイルを作らない
        UpdateProjectNameUi();
    }

    /// <summary>ホームのレタッチモードカードのボタンを、作業中プロジェクトの有無で切り替える。
    /// 有り: 「続きから開く」+「新規プロジェクトで開く」、無し: 「開く」のみ。
    /// 「有り」= 既に保存済みのファイルがある、または未保存の変更を持っている状態。
    /// 起動直後(新規パス・未編集。前回のアバター画像だけ復元)は「無し」。</summary>
    private void UpdateCompositeModeCard()
    {
        bool hasWip = File.Exists(_currentProjectPath) || (_projectDirty && HasProjectContent);
        CompositeModeButton.Content = hasWip ? "続きから開く" : "開く";
        CompositeModeNewButton.Visibility = hasWip ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateProjectNameUi() =>
        ProjectNameText.Text = Path.GetFileNameWithoutExtension(_currentProjectPath);

    private void OpenProjectsFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(ProjectService.ProjectsDir);
            Process.Start(new ProcessStartInfo(ProjectService.ProjectsDir) { UseShellExecute = true });
        }
        catch (Win32Exception) { }
        catch (IOException) { }
    }

    private const int ProjectCardWidth = 150;
    private const string RecentProjectsNoteDefault =
        "90日以上開いていないプロジェクトは自動的にゴミ箱へ移動します。";
    private DispatcherTimer? _recentNoteResetTimer;

    /// <summary>「最近のプロジェクト」欄の注記行に一時的なメッセージを出し、
    /// 数秒後に既定の説明文へ戻す。</summary>
    private void FlashRecentProjectsNote(string message)
    {
        RecentProjectsNote.Text = message;
        _recentNoteResetTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _recentNoteResetTimer.Stop();
        _recentNoteResetTimer.Tick -= RecentNoteResetTick;
        _recentNoteResetTimer.Tick += RecentNoteResetTick;
        _recentNoteResetTimer.Start();
    }

    private void RecentNoteResetTick(object? sender, EventArgs e)
    {
        _recentNoteResetTimer?.Stop();
        RecentProjectsNote.Text = RecentProjectsNoteDefault;
    }

    /// <summary>ホームの「最近のプロジェクト」列を作り直す。空なら区画ごと隠し、
    /// あればウィンドウを少し高くして収める。</summary>
    private void RefreshRecentProjectsUi()
    {
        RecentProjectsPanel.Children.Clear();
        // 「続きから開く」で開くプロジェクトを先頭に出す。
        bool IsCurrent(ProjectInfo p) => string.Equals(p.Path, _currentProjectPath, StringComparison.OrdinalIgnoreCase);
        var list = ProjectService.ListProjects(RecentProjectsShown, _currentProjectPath)
            .OrderByDescending(IsCurrent)
            .Take(RecentProjectsShown)
            .ToList();

        bool has = list.Count > 0;
        RecentProjectsSection.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        foreach (var info in list)
            RecentProjectsPanel.Children.Add(CreateProjectCard(info, IsCurrent(info)));

        if (HomePanel.Visibility == Visibility.Visible)
            Height = HomeHeight + (has ? 214 : 0); // カード + 日付 + 横スクロールバー + 注記行のぶん
    }

    private FrameworkElement CreateProjectCard(ProjectInfo info, bool isCurrent)
    {
        // 埋め込みプレビューは最大 10 秒古いので、作業中のものは今の仕上がりを見せる。
        if (isCurrent && BuildProjectPreviewJpeg() is { } latest) info = info with { PreviewJpeg = latest };

        var thumbHost = new Border
        {
            Width = ProjectCardWidth, Height = 84, CornerRadius = new CornerRadius(6),
            Background = (Brush)FindResource("InputBackgroundBrush"),
            BorderBrush = (Brush)FindResource("HairlineBrush"), BorderThickness = new Thickness(1),
            ClipToBounds = true,
        };
        if (info.PreviewJpeg is { Length: > 0 } bytes)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = ProjectCardWidth * 2;
                bmp.StreamSource = new MemoryStream(bytes);
                bmp.EndInit();
                bmp.Freeze();
                // Uniform + Border 背景をマットにして、縦写真が強く切れないようにする
                thumbHost.Child = new Image { Source = bmp, Stretch = Stretch.Uniform };
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException) { }
        }

        var stack = new StackPanel { Width = ProjectCardWidth };
        if (isCurrent)
        {
            thumbHost.SetResourceReference(Border.BorderBrushProperty, "PrimaryBrush");
            thumbHost.BorderThickness = new Thickness(2);
            var badge = new Border
            {
                CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1, 6, 2), Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = "作業中", FontSize = 10, Foreground = Brushes.White },
            };
            badge.SetResourceReference(Border.BackgroundProperty, "PrimaryBrush");
            stack.Children.Add(new Grid { Children = { thumbHost, badge } });
        }
        else stack.Children.Add(thumbHost);
        stack.Children.Add(new TextBlock
        {
            Text = info.Name, FontSize = 11, Margin = new Thickness(0, 5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = ProjectCardWidth,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
        });
        stack.Children.Add(new TextBlock
        {
            Text = info.ModifiedUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm"),
            FontSize = 10, Foreground = (Brush)FindResource("TextSecondaryBrush"),
        });

        var btn = new Button
        {
            Style = (Style)FindResource("ProjectCardButton"),
            Content = stack,
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = info.Name,
        };
        btn.Click += (_, _) => OpenProject(info.Path);
        if (isCurrent) return btn; // 編集中のものを消すと、次の自動保存で作り直されてしまう

        var deleteItem = new MenuItem { Header = "削除" };
        deleteItem.Click += (_, _) =>
        {
            ProjectService.Delete(info.Path); // ゴミ箱へ(元に戻せる)
            RefreshRecentProjectsUi();
            FlashRecentProjectsNote("ゴミ箱に移動しました。");
        };
        btn.ContextMenu = new ContextMenu
        {
            Style = (Style)FindResource("ProjectCardMenu"),
            Items = { deleteItem },
        };
        return btn;
    }

    /// <summary>新規プロジェクト用のリセット: 背景写真・アバター画像・デカール・マスク・
    /// レタッチパラメータを全て既定へ戻し、まっさらな状態にする。アバターはモード間で
    /// 共有の1枚なので位置合わせモードも空になる。</summary>
    private void ClearRetouchState()
    {
        _photoPixelBuffer = null;
        _photoPath = null;
        _missingPhotoPath = _missingAvatarPath = null;
        SetSaveLongEdge(0);
        _saveSizeFromAspect = false;
        _photoRotationQuarters = 0;
        PhotoPathText.Text = "(背景写真未選択)";

        _overlayWindow.ClearImage();
        _state.BeginBatch();
        ResetAvatarLookFields();
        _state.RotationDegrees = 0;
        _state.EndBatch();
        RefreshFromState();

        _isBlankCanvasActive = false;
        BlankCanvasColorPanel.Visibility = Visibility.Collapsed;
        RefreshBlankCanvasActiveUI();

        _compositeSkipAvatar = false;
        RefreshSkipAvatarUI();

        ClearDecalLayers();
        ExitDecalPlacementMode();
        RebuildDecalStrip();
        ClearMasks();

        if (_pristineComposite is { } d) ApplyCompositeSnapshot(d with { PhotoBuffer = null });
        _depthMap = null;
        _depthInput = null;
        _depthMapStale = false;
        _depthShowMap = false;
        _depthFocusPreview = null;
        RefreshDepthBlurUi();
        _compositePlacementInitialized = false;
        ClearCompositeSaveStatus();
        _undo.Clear();
        _cropModeEntrySnapshot = null;
        _avatarPlacementModeEntrySnapshot = null;
        _ = RenderCompositePreview();
    }

    private ProjectDto BuildProjectDto()
    {
        var s = CaptureCompositeSnapshot();
        var dto = new ProjectDto
        {
            PhotoPath = _photoPath ?? _missingPhotoPath,
            PhotoRotationQuarters = _photoRotationQuarters,
            SkipAvatar = _compositeSkipAvatar,
            BlankCanvas = s.BlankCanvas,
            AvatarPath = string.IsNullOrEmpty(_state.ImagePath) ? _missingAvatarPath : _state.ImagePath,
            AvatarLook = new AvatarLookDto(
                _state.EdgeBlurRadius,
                _state.Brightness, _state.Contrast, _state.Saturation, _state.Vibrance,
                _state.Temperature, _state.Tint, _state.Hue,
                _state.Highlights, _state.Shadows, _state.Whites, _state.Blacks,
                _state.ColorTintStrength, _state.ColorTintR, _state.ColorTintG, _state.ColorTintB,
                _state.RotationDegrees),
            PhotoLook = s.PhotoLook,
            Finish = s.Finish,
            DropShadow = s.DropShadow,
            CanvasCrop = s.CanvasCrop,
            Placement = s.Placement,
            Masks = s.Masks,
            DepthBlur = s.DepthBlur,
            SplitCount = _splitCount,
            SplitGapPx = _splitGapPx,
            SaveLongEdge = _saveLongEdge,
        };
        dto.PreviewJpegBase64 = BuildProjectPreviewBase64();
        foreach (var l in _decalLayerOrder)
        {
            dto.Decals.Add(l is null
                ? new DecalDto(true, null, 0, 0, 0, 0, 0, false, 0, 0, 0, 0, 1)
                : new DecalDto(false, l.IsFrame ? null : l.SourcePath,
                    l.X, l.Y, l.Width, l.Height, l.Rotation,
                    l.IsFrame, l.ShapeColor.R, l.ShapeColor.G, l.ShapeColor.B, l.ShapeStrokePercent, l.Opacity, l.Shape, l.Text, l.Fade,
                    l.IsFrame ? l.Style : null, l.Effects, l.DepthBlur));
        }
        foreach (var (index, decal) in _missingDecals)
            dto.Decals.Insert(Math.Min(index, dto.Decals.Count), decal);
        return dto;
    }

    /// <summary>プロジェクトを現在の UI へ適用する。DTO が指定していない画像は
    /// クリアするので、前に開いていたプロジェクトの状態は残らない。</summary>
    private void ApplyProjectDto(ProjectDto dto)
    {
        var missing = new List<string>();
        int rotation = ((dto.PhotoRotationQuarters % 4) + 4) % 4;
        _missingPhotoPath = _missingAvatarPath = null;

        // 前のプロジェクトの深度を引き継がない(null なら開いた直後に計算し直される)。
        _depthMap = null;
        _depthInput = null;
        _depthMapStale = false;

        // 背景写真
        if (!string.IsNullOrEmpty(dto.PhotoPath) && File.Exists(dto.PhotoPath) && TryLoadPhotoPixels(dto.PhotoPath!))
        {
            for (int i = 0; i < rotation && _photoPixelBuffer is { } p; i++)
                _photoPixelBuffer = ImageAdjustment.RotateClockwise90(p);
            if (_photoPixelBuffer is { } rp)
                ImageAdjustment.PrecomputeFilmGrainNoise(rp.Width, rp.Height);
            _photoRotationQuarters = rotation;
        }
        else
        {
            _photoPixelBuffer = null;
            _photoPath = null;
            _photoRotationQuarters = 0;
            if (!string.IsNullOrEmpty(dto.PhotoPath))
            {
                missing.Add(Path.GetFileName(dto.PhotoPath));
                _missingPhotoPath = dto.PhotoPath;
                _photoRotationQuarters = rotation; // パスと一緒に書き戻す
            }
            PhotoPathText.Text = "(背景写真未選択)";
        }

        // アバター
        if (!string.IsNullOrEmpty(dto.AvatarPath) && File.Exists(dto.AvatarPath))
        {
            try { _overlayWindow.LoadImage(dto.AvatarPath!); }
            catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UriFormatException or ArgumentException)
            {
                missing.Add(Path.GetFileName(dto.AvatarPath!));
                _missingAvatarPath = dto.AvatarPath;
                _overlayWindow.ClearImage();
            }
        }
        else
        {
            if (!string.IsNullOrEmpty(dto.AvatarPath))
            {
                missing.Add(Path.GetFileName(dto.AvatarPath));
                _missingAvatarPath = dto.AvatarPath;
            }
            _overlayWindow.ClearImage();
        }

        if (dto.AvatarLook is { } al)
        {
            _state.BeginBatch();
            _state.EdgeBlurRadius = al.EdgeBlurRadius;
            _state.Brightness = al.Brightness; _state.Contrast = al.Contrast;
            _state.Saturation = al.Saturation; _state.Vibrance = al.Vibrance;
            _state.Temperature = al.Temperature; _state.Tint = al.Tint; _state.Hue = al.Hue;
            _state.Highlights = al.Highlights; _state.Shadows = al.Shadows;
            _state.Whites = al.Whites; _state.Blacks = al.Blacks;
            _state.ColorTintStrength = al.ColorTintStrength;
            _state.ColorTintR = al.ColorTintR; _state.ColorTintG = al.ColorTintG; _state.ColorTintB = al.ColorTintB;
            _state.RotationDegrees = al.RotationDegrees;
            _state.EndBatch();
        }

        _compositeSkipAvatar = dto.SkipAvatar;
        RefreshSkipAvatarUI();

        var cur = CaptureCompositeSnapshot();
        var emptyMasks = new CompositeMasks(
            new EquatableArray<MaskLayerSnapshot>(Array.Empty<MaskLayerSnapshot>()),
            new EquatableArray<MaskAssignment>(Array.Empty<MaskAssignment>()));
        var cs = new CompositeSnapshot(
            dto.PhotoLook ?? cur.PhotoLook,
            dto.Finish ?? cur.Finish,
            dto.DropShadow ?? cur.DropShadow,
            dto.CanvasCrop ?? cur.CanvasCrop,
            dto.Placement ?? cur.Placement,
            RebuildDecalArray(dto.Decals),
            dto.BlankCanvas ?? cur.BlankCanvas,
            dto.Masks ?? emptyMasks,
            dto.DepthBlur ?? cur.DepthBlur,
            _photoPixelBuffer);
        ApplyCompositeSnapshot(cs);

        _splitCount = Math.Clamp(dto.SplitCount, 1, MaxSplitCount);
        _splitGapPx = Math.Clamp(dto.SplitGapPx, 0, MaxSplitGapPx);
        SetSaveLongEdge(dto.SaveLongEdge);
        _saveSizeFromAspect = _saveLongEdge == 1200 && _canvasAspectRatio == 1.3333;
        _suppressEventsDepth++;
        (_splitCount switch { 2 => Split2, 3 => Split3, 4 => Split4, _ => Split1 }).IsChecked = true;
        SplitGapBox.Text = _splitGapPx.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        RefreshSplitGapRowEnabled();
        UpdateSplitGuides();

        // 配置が保存済み(幅>0)ならそれを使う。空プロジェクトなら未初期化のままにして
        // 次に写真を読んだ時に自動推定させる。
        _compositePlacementInitialized = (dto.Placement?.CompositePlaceWidth ?? 0) > 0;
        _undo.Clear();
        _cropModeEntrySnapshot = null;
        _avatarPlacementModeEntrySnapshot = null;
        RefreshFromState();

        missing.AddRange(_missingDecals.Select(m => Path.GetFileName(m.Decal.SourcePath ?? "デカール")));
        if (missing.Count > 0)
            ShowCompositeSaveStatus(
                $"画像が見つかりません: {string.Join("、", missing.Distinct())}(元の場所に戻して開き直すと復元されます)", success: false);
    }

    private EquatableArray<DecalEntrySnapshot> RebuildDecalArray(List<DecalDto> decals)
    {
        var list = new List<DecalEntrySnapshot>();
        _missingDecals.Clear();
        int avatarAt = decals.FindIndex(d => d.IsAvatarMarker);
        for (int i = 0; i < decals.Count; i++)
        {
            var d = decals[i];
            if (d.IsAvatarMarker)
            {
                list.Add(new DecalEntrySnapshot(true, null, null, 0, 0, 0, 0, 0, false, 0, 0, 0, 0, 1));
                continue;
            }
            if (d.IsFrame && DecalShapes.FindSpec(d.Shape) is null) continue; // 廃止した図形
            ImageAdjustment.PixelBuffer? px = null;
            BitmapSource? thumb = null;
            if (!d.IsFrame)
            {
                if (string.IsNullOrEmpty(d.SourcePath)) continue;
                if (!File.Exists(d.SourcePath))
                {
                    _missingDecals.Add((i, d));
                    continue;
                }
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    // プロジェクト保存後にデカール元画像を更新していても最新を読む。
                    bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                    bmp.UriSource = new Uri(d.SourcePath);
                    bmp.EndInit();
                    bmp.Freeze();
                    px = ImageAdjustment.PrepareBuffer(bmp);
                    thumb = bmp;
                }
                catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UriFormatException or ArgumentException)
                {
                    _missingDecals.Add((i, d));
                    continue;
                }
            }
            list.Add(new DecalEntrySnapshot(false, px, thumb,
                d.X, d.Y, d.Width, d.Height, d.Rotation,
                d.IsFrame, d.ColorR, d.ColorG, d.ColorB, d.StrokePercent, d.Opacity,
                d.SourcePath, d.Shape, DecalShapes.Spec(d.Shape).HasText ? d.Text ?? DecalShapes.Spec(d.Shape).Sample : null,
                d.Fade ?? DecalShapes.Spec(d.Shape).Fade,
                d.Style ?? DecalShapes.Spec(d.Shape).Style, d.Effects ?? DecalEffects.None,
                d.DepthBlur ?? i < avatarAt)); // v1.0.6 以前はアバターの後ろのデカールだけがぼけた
        }
        return new EquatableArray<DecalEntrySnapshot>(list.ToArray());
    }
}
