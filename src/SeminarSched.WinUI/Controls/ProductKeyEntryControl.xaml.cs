using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace SeminarSched_WinUI.Controls;

/// <summary>
/// ユーザー要望「プロダクトキー入力はハイフンは自分で入れさせず、12枠用意しておき、そこに入力
/// させる。1枠目が入力されたら自動的に2枠目に移動し、逆にバックスペースが押された場合には、
/// ひとつ前の枠を削除するようにする。githubの二段階認証で用いられているような方式」への対応。
/// 4桁×3グループ（ハイフン区切り表示のみ、入力はさせない）の1文字ずつのTextBoxを並べ、自動の
/// フォーカス前進・バックスペースでの前枠削除＋フォーカス後退・貼り付け時の全枠への分配を行う。
///
/// ユーザー要望（ADR 0015のオンラインライセンスキー入力、checkpoint201）「プロダクトキーの入力は
/// 前回のような枠にしてほしい。ハイフンなどは入力させない」への対応で、グループ数・各グループの
/// 文字数・許可する文字種を呼び出し側から指定できるよう汎用化した（既定値はADR 0006の旧オフライン
/// キー＝16進4桁×3グループのまま、既存の<see cref="MainWindow.EnsureProductKeyAuthorizedAsync"/>
/// 呼び出しは変更不要）。ADR 0015側（<see cref="MainWindow.EnsureLicenseAuthorizedAsync"/>）は
/// 英数字5桁×4グループで利用する。
/// </summary>
public sealed partial class ProductKeyEntryControl : UserControl
{
    private readonly int _groupSize;
    private readonly int _groupCount;
    private readonly Func<char, bool> _isAllowedChar;
    private readonly List<TextBox> _boxes;

    public ProductKeyEntryControl(int groupSize = 4, int groupCount = 3, Func<char, bool>? isAllowedChar = null)
    {
        InitializeComponent();

        _groupSize = groupSize;
        _groupCount = groupCount;
        _isAllowedChar = isAllowedChar ?? Uri.IsHexDigit;
        _boxes = new List<TextBox>(_groupSize * _groupCount);

        for (var group = 0; group < _groupCount; group++)
        {
            if (group > 0)
            {
                RootPanel.Children.Add(new TextBlock
                {
                    Text = "-",
                    FontSize = 16,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }

            for (var i = 0; i < _groupSize; i++)
            {
                // WinUIの既定TextBoxStyleはTextControlThemeMinWidthから約72pxの既定MinWidthを
                // 持っており、TextBox単体にWidthを明示指定するだけではこの既定MinWidthに負けて
                // 広いまま描画される（実機で確認済み、1文字あたりの枠が指定値より明らかに広かった
                // 原因）。MinWidth/MinHeightも明示的に0へ上書きし、Widthが確実に効くようにする。
                var box = new TextBox
                {
                    Width = 24,
                    Height = 36,
                    MinWidth = 0,
                    MinHeight = 0,
                    // VerticalContentAlignment=Centerだけでは、WinUI既定のTextBoxテンプレートに
                    // 残る上部の余白（Header行の名残など）の影響で、実機では文字が枠の中心より
                    // 明らかに上寄りに描画されることが実測で確認された（枠の中心y≈377pxに対し、
                    // 文字の中心y≈370.5pxと、約6.5px上に寄っていた）。この分だけ上パディングを
                    // 足して下へ押し下げ、見た目の中心に合わせる。
                    Padding = new Thickness(0, 7, 0, 0),
                    MaxLength = 1,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    TextAlignment = TextAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    CharacterCasing = CharacterCasing.Upper,
                };
                box.BeforeTextChanging += Box_BeforeTextChanging;
                box.TextChanged += Box_TextChanged;
                box.KeyDown += Box_KeyDown;
                box.GotFocus += Box_GotFocus;
                box.Paste += Box_Paste;
                _boxes.Add(box);
                RootPanel.Children.Add(box);
            }
        }
    }

    /// <summary>全枠を連結した入力値（ハイフン無し）。旧オフラインキー
    /// （<see cref="SeminarSched.Domain.Licensing.ProductKeyService"/>）・新オンラインキー
    /// （<see cref="SeminarSched.Domain.Licensing.OnlineLicenseKey"/>）とも、検証側がハイフン等の
    /// 余計な文字を無視して解釈する仕様のため、ハイフン無しのままそれぞれのValidate/Normalizeへ
    /// 渡して問題ない。</summary>
    public string Value => string.Concat(_boxes.Select(b => b.Text));

    public void FocusFirst() => _boxes[0].Focus(FocusState.Programmatic);

    public void ResetAndFocus()
    {
        foreach (var box in _boxes)
        {
            box.Text = string.Empty;
        }

        FocusFirst();
    }

    private void Box_BeforeTextChanging(TextBox sender, TextBoxBeforeTextChangingEventArgs args)
        => args.Cancel = args.NewText.Length > 0 && !args.NewText.All(_isAllowedChar);

    private void Box_TextChanged(object sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender;
        if (box.Text.Length != 1)
        {
            return;
        }

        var index = _boxes.IndexOf(box);
        if (index < _boxes.Count - 1)
        {
            _boxes[index + 1].Focus(FocusState.Programmatic);
        }
    }

    // バックスペース時、自枠が既に空ならひとつ前の枠へ移動してその内容を消す（GitHubの二段階認証
    // コード入力と同じ、連続バックスペースで後ろから1文字ずつ消えていく挙動）。自枠に文字が残って
    // いる場合は既定の削除動作に任せる（次のバックスペースでこのハンドラーに入る）。
    private void Box_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Back)
        {
            return;
        }

        var box = (TextBox)sender;
        if (box.Text.Length > 0)
        {
            return;
        }

        var index = _boxes.IndexOf(box);
        if (index <= 0)
        {
            return;
        }

        _boxes[index - 1].Text = string.Empty;
        _boxes[index - 1].Focus(FocusState.Programmatic);
        e.Handled = true;
    }

    // フォーカスを得た枠の既存の1文字を選択状態にしておき、そのまま入力すれば上書きできるようにする
    // （戻って1文字だけ直したい場合に、まず削除してから入力し直す手間を無くす）。
    private static void Box_GotFocus(object sender, RoutedEventArgs e) => ((TextBox)sender).SelectAll();

    // キー全体をコピー＆ペーストする使い方（プロダクトキー・ライセンスキーはメール等でまとめて
    // 配布されるため）にも対応する。貼り付けた文字列から許可文字だけを取り出し（ハイフンや、
    // コピー元の表示フォーマットに含まれる区切り文字・改行等はここで自動的に除外される）、
    // 貼り付け開始位置以降の枠へ1文字ずつ分配する。
    private async void Box_Paste(object sender, TextControlPasteEventArgs e)
    {
        e.Handled = true;
        var dataPackageView = Clipboard.GetContent();
        if (!dataPackageView.Contains(StandardDataFormats.Text))
        {
            return;
        }

        var text = await dataPackageView.GetTextAsync();
        var allowed = new string(text.Where(_isAllowedChar).ToArray()).ToUpperInvariant();
        if (allowed.Length == 0)
        {
            return;
        }

        var startIndex = _boxes.IndexOf((TextBox)sender);
        for (var i = 0; i < allowed.Length && startIndex + i < _boxes.Count; i++)
        {
            _boxes[startIndex + i].Text = allowed[i].ToString();
        }

        var nextIndex = Math.Min(startIndex + allowed.Length, _boxes.Count - 1);
        _boxes[nextIndex].Focus(FocusState.Programmatic);
    }
}
