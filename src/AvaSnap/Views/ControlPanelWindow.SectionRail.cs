using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AvaSnap.Views;

// ---- 目次: 設定カード列の左(プレビューとの境目)に縦に並ぶアイコン。押すとその項目までスクロールし、着いた
//      カードを一瞬光らせる(下の方の項目は上端まで来ないので、どれかを示すため)。
//      スクロールバーも兼ねる: 色の付いた所が今の位置で、上下にドラッグするとスクロールする。 ----
public partial class ControlPanelWindow
{
    /// <summary>目次の1項目。範囲は <paramref name="First"/> の上端から <paramref name="Last"/> の下端まで
    /// (<paramref name="EndsBefore"/> があればその手前まで)。</summary>
    private sealed record RailSection(Button Button, FrameworkElement First, FrameworkElement Last, FrameworkElement? EndsBefore = null);

    private RailSection[]? _railSections;

    private RailSection[] RailSections => _railSections ??=
    [
        new(RailImages, AvatarImageCard, PhotoLookCard), // 左右2列をまとめて1項目
        new(RailFinish, FinishCard, FinishCard, DepthSection),
        new(RailDepth, DepthSection, FinishCard),
        new(RailDecal, DecalCard, DecalCard),
        new(RailMask, MaskLayerCard, MaskLayerCard),
    ];

    /// <summary>カード列の中での範囲。</summary>
    private Rect RailBounds(RailSection s)
    {
        Rect Of(FrameworkElement e) => e.TransformToAncestor(CardsGrid).TransformBounds(new Rect(e.RenderSize));
        Rect first = Of(s.First), last = Of(s.Last);
        double bottom = s.EndsBefore is { } next ? Of(next).Top - 24 : last.Bottom; // 24 = 区切り線の手前まで
        return new Rect(first.TopLeft, new Point(s.Button == RailImages ? last.Right : first.Right, Math.Max(first.Top, bottom)));
    }

    private void RailButton_Click(object sender, RoutedEventArgs e)
    {
        int index = Array.FindIndex(RailSections, s => s.Button == sender);
        ScrollCardsTo(RailStops()[index]);
        FlashRailSection(RailSections[index], RailBounds(RailSections[index]));
    }

    // ---- 目次の上の位置 ⇔ スクロール位置 ----
    // 目次の上の位置は「何番目のアイコンか」で表す(0 = 最初のアイコン、0.5 = 最初と次の真ん中)。

    private const double RailStep = 42;  // アイコンの間隔(36 + 上下の余白 3)
    private const double RailThumbSize = 36;
    private const double RailTailPixels = 300; // 最後の項目が画面より長いとき、アイコン1つ分のドラッグで進む量

    /// <summary>各項目が「そのアイコンの位置」になるスクロール位置。上端まで来られない下の方の項目は、
    /// 位置が重ならないよう、終わりの手前に少しずつずらして並べる(その項目は必ず全体が見える)。</summary>
    private double[] RailStops()
    {
        double max = CompositeCardsScrollViewer.ScrollableHeight;
        int last = RailSections.Length - 1;
        double gap = Math.Min(60, max / (2 * last));
        return RailSections
            .Select((s, i) => i == 0 ? 0 : Math.Max(0, Math.Min(RailBounds(s).Top - (s.First == DepthSection ? 8 : 0), max - (last - i) * gap)))
            .ToArray();
    }

    private double RailPositionOf(double offset)
    {
        var stops = RailStops();
        int last = stops.Length - 1;
        if (offset >= stops[last]) return stops[last] <= 0 ? 0 : last + (offset - stops[last]) / RailTailPixels;
        int i = Math.Max(0, Array.FindLastIndex(stops, s => s <= offset));
        return i + Math.Max(0, offset - stops[i]) / (stops[i + 1] - stops[i]);
    }

    private double OffsetOfRail(double position)
    {
        var stops = RailStops();
        int last = stops.Length - 1;
        double max = CompositeCardsScrollViewer.ScrollableHeight;
        if (position <= 0) return 0;
        if (position >= last) return Math.Min(max, stops[last] + (position - last) * RailTailPixels);
        int i = (int)position;
        return stops[i] + (position - i) * (stops[i + 1] - stops[i]);
    }

    /// <summary>今の位置の色を動かす。</summary>
    private void UpdateRail()
    {
        if (!CardsGrid.IsVisible || CompositeCardsScrollViewer.ViewportHeight <= 0) return;
        RailThumb.Child ??= BuildRailThumbIcons();
        double position = Math.Min(RailPositionOf(_railDragTarget ?? CompositeCardsScrollViewer.VerticalOffset), RailSections.Length - 1);
        RailThumb.Clip = new RectangleGeometry(
            new Rect(0, position * RailStep + (RailStep - RailThumbSize) / 2, RailThumbSize, RailThumbSize), 9, 9);
    }

    private StackPanel BuildRailThumbIcons()
    {
        var icons = new StackPanel();
        foreach (var s in RailSections)
        {
            var canvas = new Canvas { Width = 24, Height = 24 };
            canvas.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse((string)s.Button.Content),
                Stroke = Brushes.White,
                StrokeThickness = 2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
            });
            icons.Children.Add(new Viewbox { Width = 20, Height = 20, Margin = new Thickness(0, (RailStep - 20) / 2, 0, (RailStep - 20) / 2), Child = canvas });
        }
        return icons;
    }

    private void CompositeCards_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource == CompositeCardsScrollViewer) UpdateRail(); // 中の横スクロールなどは無視
    }

    // 自分で動かし始めたら、目次からの移動をやめる。
    private void CompositeCards_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => StopCardsScroll();

    private void CompositeCards_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.PageUp or Key.PageDown) StopCardsScroll();
    }

    // ---- 目次のドラッグ ----

    private double? _railPressedAt;   // 押した高さ。押していなければ null
    private double _railGrab;         // つかんだ所と、色の中心とのずれ
    private double? _railDragTarget;  // ドラッグ中の行き先(スクロール位置)
    private TimeSpan _railDragTime;

    private void SectionRail_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _railPressedAt = e.GetPosition(RailThumb).Y;

    private void SectionRail_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_railPressedAt is not { } pressedAt) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndRailDrag();
            return;
        }
        double y = e.GetPosition(RailThumb).Y;
        if (_railDragTarget is null)
        {
            if (Math.Abs(y - pressedAt) < SystemParameters.MinimumVerticalDragDistance) return;
            SectionRail.CaptureMouse(); // ボタンから取り上げるので、離してもクリックにはならない
            _railPressedAt = pressedAt; // 取り上げたときの LostMouseCapture で消えないように
            BeginRailDrag(pressedAt);
        }
        DragRailTo(y);
        e.Handled = true;
    }

    private void SectionRail_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => EndRailDrag();

    private void SectionRail_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (e.OriginalSource == SectionRail) EndRailDrag();
    }

    private void SectionRail_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        StopCardsScroll();
        CompositeCardsScrollViewer.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
        e.Handled = true;
    }

    private void BeginRailDrag(double y)
    {
        StopCardsScroll();
        double offset = CompositeCardsScrollViewer.VerticalOffset;
        double position = RailPositionOf(offset);
        double shown = (Math.Min(position, RailSections.Length - 1) + 0.5) * RailStep;
        // 色の所をつかんだらそのまま、それ以外なら押した所へ色が来る。
        _railGrab = Math.Abs(y - shown) <= RailThumbSize / 2 ? y - (position + 0.5) * RailStep : 0;
        _railDragTarget = offset;
        _railDragTime = TimeSpan.Zero;
        CompositionTarget.Rendering -= RailDrag_Rendering;
        CompositionTarget.Rendering += RailDrag_Rendering;
    }

    private void DragRailTo(double y)
    {
        _railDragTarget = OffsetOfRail((y - _railGrab) / RailStep - 0.5);
        UpdateRail();
    }

    private void EndRailDrag()
    {
        _railPressedAt = null;
        if (_railDragTarget is { } target)
        {
            CompositionTarget.Rendering -= RailDrag_Rendering;
            CompositeCardsScrollViewer.ScrollToVerticalOffset(target);
            _railDragTarget = null;
        }
        if (SectionRail.IsMouseCaptured) SectionRail.ReleaseMouseCapture();
    }

    // 長い項目ではマウスの1ピクセルが数十ピクセルのスクロールになるので、カクつかないよう行き先へなめらかに寄せる。
    private void RailDrag_Rendering(object? sender, EventArgs e)
    {
        if (_railDragTarget is not { } target) return;
        var now = ((RenderingEventArgs)e).RenderingTime;
        double dt = _railDragTime == TimeSpan.Zero ? 1 / 60.0 : (now - _railDragTime).TotalSeconds;
        _railDragTime = now;
        double at = CompositeCardsScrollViewer.VerticalOffset;
        double next = Math.Abs(target - at) < 0.5 ? target : at + (target - at) * (1 - Math.Exp(-dt / 0.04));
        if (next != at) CompositeCardsScrollViewer.ScrollToVerticalOffset(next);
    }

    // ---- なめらかなスクロール(ScrollViewer の位置は直接アニメーションできないので中継する) ----

    private static readonly DependencyProperty CardsScrollOffsetProperty = DependencyProperty.Register(
        "CardsScrollOffset", typeof(double), typeof(ControlPanelWindow),
        new PropertyMetadata(0.0, (d, e) =>
        {
            var window = (ControlPanelWindow)d;
            if (window._isCardsScrolling) window.CompositeCardsScrollViewer.ScrollToVerticalOffset((double)e.NewValue);
        }));

    private bool _isCardsScrolling;

    private void ScrollCardsTo(double offset)
    {
        StopCardsScroll();
        // どこへ動いたかが分かるよう、Windows の「アニメーション効果」がオフでも必ず滑らせる。
        var move = new DoubleAnimation(CompositeCardsScrollViewer.VerticalOffset, offset, TimeSpan.FromMilliseconds(450))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
        };
        _isCardsScrolling = true;
        move.Completed += (_, _) =>
        {
            if (_cardsScroll == move) StopCardsScroll();
        };
        _cardsScroll = move;
        BeginAnimation(CardsScrollOffsetProperty, move);
    }

    private DoubleAnimation? _cardsScroll;

    private void StopCardsScroll()
    {
        if (!_isCardsScrolling) return;
        _isCardsScrolling = false;
        _cardsScroll = null;
        BeginAnimation(CardsScrollOffsetProperty, null);
    }

    // ---- 着いた項目を光らせる ----

    private void FlashRailSection(RailSection section, Rect bounds)
    {
        if (section.First == DepthSection)
        {
            // カードの中の一部分なので、カードの枠と重ならないよう少し内側を囲む。
            bounds = new Rect(new Point(bounds.Left - 7, bounds.Top - 7), new Point(bounds.Right + 7, bounds.Bottom - 5));
        }
        Canvas.SetLeft(RailFlash, bounds.Left);
        Canvas.SetTop(RailFlash, bounds.Top);
        RailFlash.Width = bounds.Width;
        RailFlash.Height = bounds.Height;
        RailFlash.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            KeyFrames =
            {
                new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1000))),
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1600))),
            },
        });
    }
}
