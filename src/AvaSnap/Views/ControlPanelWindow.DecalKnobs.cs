using System.Windows;
using System.Windows.Controls;
using AvaSnap.Services;

namespace AvaSnap.Views;

// ---- デカールのつまみ: 種類ごとの行(DecalKnobs.For)と、全デカール共通の「効果」の行。
//      名前 | スライダー | 数値欄 | 単位 の1行をコードで組み、どちらから変えてももう一方をそろえる。 ----
public partial class ControlPanelWindow
{
    private sealed class DecalRow
    {
        public required Grid Root;
        public required Slider Slider;
        public required TextBox Box;
        public required double Step;
        public required Func<DecalLayer, double> Get;
        public required Action<DecalLayer, double> Set;
        public required Func<DecalLayer, bool> IsShown;

        /// <summary>表示を実際の値に合わせる。<paramref name="keepBox"/> は入力中の欄を書き換えないため。</summary>
        public void Show(double value, bool keepBox = false)
        {
            Slider.Value = value;
            if (!keepBox) Box.Text = value.ToString("0.#");
        }
    }

    private readonly List<DecalRow> _decalKnobRows = new(), _decalEffectRows = new();
    private DecalShape? _decalKnobShape; // _decalKnobRows を組んだときの種類

    private DecalRow AddDecalRow(Panel panel, List<DecalRow> rows, string label, string tip, double min, double max, string unit, double step,
        Func<DecalLayer, double> get, Action<DecalLayer, double> set, Func<DecalLayer, bool>? isShown = null)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, new GridLength(18) })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });

        var name = new TextBlock { Text = label, ToolTip = tip, Width = 78, Style = (Style)FindResource("SliderRowLabel") };
        var slider = new Slider { Minimum = min, Maximum = max, SmallChange = step, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var box = new TextBox { Style = (Style)FindResource("SliderRowBox") };
        var suffix = new TextBlock { Text = unit, Width = double.NaN, Margin = new Thickness(4, 0, 0, 0), Style = (Style)FindResource("SliderRowLabel") };
        foreach (var (element, column) in new (UIElement, int)[] { (name, 0), (slider, 1), (box, 2), (suffix, 3) })
        {
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }
        System.Windows.Automation.AutomationProperties.SetName(slider, label);
        System.Windows.Automation.AutomationProperties.SetName(box, label);

        var row = new DecalRow { Root = grid, Slider = slider, Box = box, Step = step, Get = get, Set = set, IsShown = isShown ?? (_ => true) };
        slider.PreviewMouseLeftButtonDown += PhotoColorSliderMouseDown;
        slider.PreviewMouseLeftButtonUp += PhotoColorSliderMouseUp;
        slider.ValueChanged += (_, e) => ChangeDecalRow(row, e.NewValue, fromBox: false);
        box.GotFocus += Field_GotFocus;
        box.TextChanged += (_, _) =>
        {
            if (double.TryParse(box.Text, out double typed) && double.IsFinite(typed)) ChangeDecalRow(row, typed, fromBox: true);
        };
        box.LostFocus += (s, e) =>
        {
            Field_LostFocus(s, e);
            if (_placingDecal is { } decal) SyncDecalRow(row, decal); // 範囲外や空の欄を、実際の値へ戻す
        };
        rows.Add(row);
        panel.Children.Add(grid);
        return row;
    }

    private void ChangeDecalRow(DecalRow row, double value, bool fromBox)
    {
        if (_suppressEvents || _placingDecal is not { } decal) return;
        value = Math.Clamp(Math.Round(value / row.Step) * row.Step, row.Slider.Minimum, row.Slider.Maximum);
        _suppressEventsDepth++;
        row.Show(value, keepBox: fromBox);
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        row.Set(decal, value);
    }

    private void SyncDecalRow(DecalRow row, DecalLayer decal)
    {
        _suppressEventsDepth++;
        bool shown = row.IsShown(decal);
        row.Root.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (shown) row.Show(row.Get(decal), keepBox: row.Box.IsKeyboardFocused && double.TryParse(row.Box.Text, out double typed) && typed == row.Get(decal));
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
    }

    // ---- 種類ごとのつまみ ----

    private void UpdateDecalKnobRows(DecalLayer decal)
    {
        if (_decalKnobShape != decal.Shape)
        {
            _decalKnobShape = decal.Shape;
            _decalKnobRows.Clear();
            DecalKnobRows.Children.Clear();
            foreach (var knob in DecalKnobs.For(decal.Shape))
                AddDecalRow(DecalKnobRows, _decalKnobRows, knob.Label, knob.Tip, knob.Min, knob.Max, knob.Unit, knob.Step,
                    d => knob.Get(d.Params), (d, v) => ApplyDecalKnob(d, knob, v),
                    knob.OnlyWhenScattered ? d => d.Style.Count > 1 : null);
        }
        foreach (var row in _decalKnobRows) SyncDecalRow(row, decal);
    }

    private void ApplyDecalKnob(DecalLayer decal, DecalKnob knob, double value)
    {
        var after = knob.Set(decal.Params, value);
        if (after == decal.Params) return;
        decal.Fade = after.Fade;
        decal.Style = after.Style;
        if (!knob.ChangesPixels)
        {
            foreach (var row in _decalKnobRows) row.Root.Visibility = row.IsShown(decal) ? Visibility.Visible : Visibility.Collapsed;
            ScheduleCompositeRender();
        }
        else if (after.Text is { } text && text != decal.Text) ChangeDecalText(_ => text);
        else RerasterizeShapeDecal(decal);
    }

    // ---- 共通の効果 ----

    private DecalRow? _decalRotationRow;

    private void BuildDecalEffectRows()
    {
        if (_decalEffectRows.Count > 0) return;
        void Add(string label, string tip, Func<DecalEffects, double> get, Func<DecalEffects, double, DecalEffects> set, Func<DecalLayer, bool>? isShown = null) =>
            AddDecalRow(DecalEffectRows, _decalEffectRows, label, tip, 0, 100, "%", 1, d => get(d.Effects), (d, v) =>
            {
                d.Effects = set(d.Effects, v);
                ScheduleCompositeRender();
            }, isShown);

        _decalRotationRow = AddDecalRow(DecalEffectRows, _decalEffectRows, "回転", "デカールの傾き(時計回り)", -180, 180, "°", 1, d => ShownRotation(d.Rotation), (d, v) =>
        {
            d.Rotation = v;
            UpdateDecalHandles();
            ScheduleCompositeRender();
        });
        Add("影", "後ろに落ちる影", e => e.Shadow, (e, v) => e with { Shadow = v });
        Add("ぼかし", "デカール全体のぼかし", e => e.Blur, (e, v) => e with { Blur = v });
        // 「枠なし」は上がだんだん消える暗がりなので、沿わせる形が無い。
        Add("フチ", "形に沿った白いフチ", e => e.Outline, (e, v) => e with { Outline = v }, d => !d.IsFrame || d.Shape != DecalShape.NovelPlain);
        Add("光彩", "デカールの色で、まわりを光らせる", e => e.Glow, (e, v) => e with { Glow = v });
    }

    /// <summary>回転ハンドルは何周でも回せるので、-180..180 に直して見せる。</summary>
    private static double ShownRotation(double degrees)
    {
        double r = Math.Round(degrees % 360, 1);
        return r > 180 ? r - 360 : r < -180 ? r + 360 : r;
    }

    private void UpdateDecalEffectRows()
    {
        UpdateDecalDepthRow();
        bool placing = _isDecalPlacementModeActive && _placingDecal is not null;
        DecalEffectsPanel.Visibility = placing ? Visibility.Visible : Visibility.Collapsed;
        if (!placing) return;
        BuildDecalEffectRows();
        foreach (var row in _decalEffectRows) SyncDecalRow(row, _placingDecal!);
    }

    // ---- 被写界深度をかけるか(デカールごと)。被写界深度がオンのときだけ出す ----

    private void UpdateDecalDepthRow()
    {
        var decal = _isDecalPlacementModeActive && _depthBlurEnabled ? _placingDecal : null;
        DecalDepthRow.Visibility = decal is null ? Visibility.Collapsed : Visibility.Visible;
        if (decal is null) return;
        _suppressEventsDepth++;
        DecalDepthToggle.IsChecked = decal.DepthBlur;
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
    }

    private void DecalDepthToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _placingDecal is not { } decal) return;
        _undo.BeginChange();
        decal.DepthBlur = DecalDepthToggle.IsChecked == true;
        _undo.CommitChange();
        ScheduleCompositeRender();
    }

    private void DecalEffectsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (DecalEffectsToggle.IsChecked == true)
            Dispatcher.BeginInvoke(() => DecalEffectRows.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
