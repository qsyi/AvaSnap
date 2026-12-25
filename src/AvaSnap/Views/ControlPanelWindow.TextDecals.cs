using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using AvaSnap.Services;

namespace AvaSnap.Views;

// ---- セリフ系デカール(メッセージ窓・吹き出し・選択肢・文字だけ)。図形デカールの
//      一種として同じ配置モードに乗り、違いは DecalLayer.Text を持つことだけ。
//      描画は DecalTextRenderer。 ----
public partial class ControlPanelWindow
{
    private string? _lastDecalName;     // 次に追加する窓へ引き継ぐ
    private string _lastDecalFont = "";

    private void AddTextDecalButton_Click(object sender, RoutedEventArgs e)
    {
        if (TextDecalTiles.Children.Count == 0)
            foreach (var spec in DecalShapes.All.Where(s => s.HasText)) TextDecalTiles.Children.Add(BuildShapeTile(spec));
        AddTextDecalPopup.IsOpen = true;
    }

    /// <summary>追加時の箱の大きさと、つまみの値。文字の大きさは箱の幅に対する%で持つので、
    /// どの縦横比のキャンバスでも見た目が同じになるよう短辺から換算する。</summary>
    private static (double Width, double Height, double Amount) InitialTextLayout(DecalShapeSpec spec, double canvasW, double canvasH, DecalText text)
    {
        double shorter = Math.Min(canvasW, canvasH);
        double w = (spec.Square ? shorter : canvasW) * spec.WidthFraction, h = shorter * spec.HeightFraction;
        if (spec.Shape == DecalShape.TextOnly)
        {
            var natural = DecalTextRenderer.NaturalSize(spec.Shape, text)!.Value;
            return (h * natural.Width / natural.Height, h, spec.Amount);
        }
        return (w, h, Math.Clamp(spec.Amount * shorter / w, spec.AmountMin, spec.AmountMax));
    }

    /// <summary>横に伸ばしても文字の大きさは変えない(% は幅に対する値なので逆数で直す)。
    /// 引き伸ばしで文字が歪んで見えないよう、ドラッグ中もその場で焼き直す。</summary>
    private void RefitTextAfterStretch(DecalLayer decal)
    {
        var spec = DecalShapes.Spec(decal.Shape);
        decal.ShapeStrokePercent = Math.Clamp(_decalHandleStartAmount * _decalHandleStartWidth / decal.Width, spec.AmountMin, spec.AmountMax);
        double scale = Math.Min(1.0, 1100 / Math.Max(decal.Width, decal.Height));
        decal.Pixels = ShapeRasterizer.Rasterize(decal.Shape, (int)(decal.Width * scale), (int)(decal.Height * scale),
            decal.ShapeColor, decal.ShapeStrokePercent, decal.Text);
    }

    // ---- 入力パネル ----

    private void UpdateDecalTextPanel(DecalLayer decal, DecalShapeSpec spec)
    {
        DecalTextPanel.Visibility = spec.HasText ? Visibility.Visible : Visibility.Collapsed;
        if (decal.Text is not { } text) return;

        _suppressEventsDepth++;
        DecalNameRow.Visibility = spec.HasName ? Visibility.Visible : Visibility.Collapsed;
        DecalTextHint.Visibility = spec.Shape == DecalShape.Choices ? Visibility.Visible : Visibility.Collapsed;
        // 同じ内容を入れ直すと、入力位置や日本語変換が途切れる。
        string shown = text.Text.Replace("\n", Environment.NewLine);
        if (Normalize(DecalTextBox.Text) != text.Text) ReplaceBoxText(DecalTextBox, shown);
        if (DecalNameBox.Text != text.Name) ReplaceBoxText(DecalNameBox, text.Name);
        RefreshDecalFontButton(text.Font);
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
    }

    /// <summary>欄自身の Undo 履歴ごと入れ替える。残すと、次の Ctrl+Z で別のデカールの
    /// 文字が戻ってきてしまう。</summary>
    private static void ReplaceBoxText(TextBox box, string text)
    {
        box.IsUndoEnabled = false;
        box.Text = text;
        box.IsUndoEnabled = true;
    }

    private static string Normalize(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>追加直後、そのまま打ち込めるように見本の文字を選択しておく。</summary>
    private void FocusDecalText() => Dispatcher.BeginInvoke(() =>
    {
        if (_placingDecal?.Text is null || !IsActive) return; // 他のアプリの入力を奪わない
        DecalTextBox.Focus();
        DecalTextBox.SelectAll();
    }, DispatcherPriority.Input);

    private void DecalTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        ChangeDecalText(t => t with { Text = Normalize(DecalTextBox.Text) });
    }

    private void DecalNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _lastDecalName = DecalNameBox.Text;
        ChangeDecalText(t => t with { Name = DecalNameBox.Text });
    }

    /// <summary>配置中のデカールの文字設定を差し替えて描き直す。中身で大きさが決まる種類は、
    /// 文字(ボタン)の大きさと中心を保ったまま箱を合わせる。</summary>
    private void ChangeDecalText(Func<DecalText, DecalText> change)
    {
        if (_placingDecal is not { Text: { } before } decal) return;
        var after = change(before);
        if (after == before) return;
        if (DecalTextRenderer.NaturalSize(decal.Shape, before) is { } from && DecalTextRenderer.NaturalSize(decal.Shape, after) is { } to)
        {
            double h = decal.Height * to.Height / from.Height;
            double w = decal.Shape == DecalShape.TextOnly ? h * to.Width / to.Height : decal.Width;
            decal.X += (decal.Width - w) / 2;
            decal.Y += (decal.Height - h) / 2;
            decal.Width = w;
            decal.Height = h;
        }
        else if (decal.Shape == DecalShape.SpeechBubble && after.TailLength != before.TailLength)
        {
            // 本体と文字の大きさはそのままに、しっぽのぶんだけ箱を広げる。
            var size = DecalTextRenderer.ResizeForTail(decal.Width, decal.Height, before, after);
            decal.ShapeStrokePercent *= decal.Width / size.Width;
            decal.X += (decal.Width - size.Width) / 2;
            decal.Y += (decal.Height - size.Height) / 2;
            decal.Width = size.Width;
            decal.Height = size.Height;
            _suppressEventsDepth++;
            ShapeDecalStrokeSlider.Value = decal.ShapeStrokePercent;
            _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        }
        decal.Text = after;
        RerasterizeShapeDecal(decal);
        UpdateDecalHandles();
    }

    // ---- 入力1回(欄に入ってから出るまで)を1 Undo ステップにする。入力中の Ctrl+Z は
    //      テキスト欄自身に任せる(ControlPanelWindow_PreviewKeyDown)。 ----
    private bool _decalTextEditing;

    private void DecalText_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_decalTextEditing) return;
        _decalTextEditing = true;
        _undo.BeginChange();
    }

    private void DecalText_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // 別アプリへ切り替えただけ、または名前欄とセリフ欄の行き来なら続ける。
        if (e.NewFocus is null && !IsActive || e.NewFocus == DecalTextBox || e.NewFocus == DecalNameBox) return;
        EndDecalTextEdit();
    }

    private void EndDecalTextEdit()
    {
        if (!_decalTextEditing) return;
        _decalTextEditing = false;
        _undo.CommitChange();
        if (DecalTextBox.IsKeyboardFocusWithin || DecalNameBox.IsKeyboardFocusWithin) Keyboard.ClearFocus();
    }

    // ---- フォント ----

    /// <summary>フォント一覧の1行。見本の書体は表示されるときに初めて調べる(数百個を
    /// 開いた瞬間に全部読むと待たされるため)。</summary>
    public sealed class DecalFontItem(string source, string label)
    {
        public string Source { get; } = source; // DecalText.Font に入る名前。空 = 同梱
        public string Label { get; } = label;
        private FontFamily? _preview;

        public FontFamily Preview => _preview ??= CanDraw() ? DecalTextRenderer.ResolveFont(Source) : DecalTextRenderer.ResolveFont("");

        // 記号フォントで名前を書くと読めないので、その場合は同梱フォントで書く。
        private bool CanDraw()
        {
            if (Source.Length == 0) return true;
            try
            {
                return new Typeface(new FontFamily(Source), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal).TryGetGlyphTypeface(out var g)
                    && !g.Symbol && Label.Where(c => !char.IsWhiteSpace(c)).All(c => g.CharacterToGlyphMap.ContainsKey(c));
            }
            catch (Exception)
            {
                return false; // 壊れたフォントファイル
            }
        }

        public override string ToString() => Label; // 一覧でのキー入力検索に使われる
    }

    private List<DecalFontItem>? _decalFonts;

    private List<DecalFontItem> DecalFonts()
    {
        if (_decalFonts is not null) return _decalFonts;
        var japanese = XmlLanguage.GetLanguage("ja-jp");
        var fonts = new List<(bool Japanese, DecalFontItem Item)>();
        foreach (var family in Fonts.SystemFontFamilies)
        {
            try
            {
                // 日本語の名前を持つフォントを先に並べる(セリフに使えるものがすぐ見つかるように)。
                bool isJapanese = family.FamilyNames.TryGetValue(japanese, out var name);
                fonts.Add((isJapanese, new DecalFontItem(family.Source, isJapanese ? name! : family.Source)));
            }
            catch (Exception)
            {
                // 壊れたフォントは一覧に出さない
            }
        }
        _decalFonts = new List<DecalFontItem> { new("", "丸ゴシック(標準)") };
        _decalFonts.AddRange(fonts.OrderByDescending(f => f.Japanese).ThenBy(f => f.Item.Label, StringComparer.CurrentCulture).Select(f => f.Item));
        return _decalFonts;
    }

    private void RefreshDecalFontButton(string font)
    {
        var item = DecalFonts().FirstOrDefault(f => string.Equals(f.Source, font, StringComparison.OrdinalIgnoreCase));
        DecalFontButtonText.Text = item?.Label ?? $"{font}(このPCにありません)";
        DecalFontButtonText.FontFamily = item?.Preview ?? DecalTextRenderer.ResolveFont("");
    }

    private void DecalFontButton_Click(object sender, RoutedEventArgs e)
    {
        if (_placingDecal?.Text is not { } text) return;
        _suppressEventsDepth++;
        DecalFontList.ItemsSource = DecalFonts();
        DecalFontList.SelectedItem = DecalFonts().FirstOrDefault(f => string.Equals(f.Source, text.Font, StringComparison.OrdinalIgnoreCase));
        _suppressEventsDepth = Math.Max(0, _suppressEventsDepth - 1);
        DecalFontPopup.IsOpen = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (DecalFontList.SelectedItem is { } selected) DecalFontList.ScrollIntoView(selected);
            if (IsActive) DecalFontList.Focus();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>選ぶたびに写真へ反映し、一覧は開いたままにする(見比べながら選べるように)。</summary>
    private void DecalFontList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || DecalFontList.SelectedItem is not DecalFontItem item) return;
        _lastDecalFont = item.Source;
        _undo.BeginChange();
        ChangeDecalText(t => t with { Font = item.Source });
        _undo.CommitChange();
        RefreshDecalFontButton(item.Source);
    }
}
