using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MirrorFlux.Controls;
using MirrorFlux.Input;
using MirrorFlux.Models;

namespace MirrorFlux;

/// <summary>
/// [menu.名前] の外部実行メニュー。↑↓で選んで Enter、または項目の選択キーで即決する。Esc で中止。
/// </summary>
public partial class CommandMenuDialog : RetroDialogWindow
{
    private readonly CommandMenu _menu;
    private readonly List<Border> _options = [];
    private int _selectedIndex;

    /// <summary>選んだ項目。中止したときは null。</summary>
    public CommandMenuItem? SelectedItem { get; private set; }

    /// <summary>メニューの見出しと対象の説明を出し、項目を選択キーとともに並べる。</summary>
    public CommandMenuDialog(CommandMenu menu, string targetText)
    {
        InitializeComponent();
        _menu = menu;
        Title = menu.DisplayTitle;
        DialogHeader.TitleText = menu.DisplayTitle;
        TargetText.Text = targetText;
        foreach (var item in menu.Items)
        {
            // 選択肢の見た目はソート設定と同じ（選択中は背景と下線）。
            var row = new Grid { VerticalAlignment = VerticalAlignment.Center };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var keyText = new TextBlock { Text = CommandMenu.KeyName(item.Key), FontWeight = FontWeights.Bold };
            keyText.SetResourceReference(TextBlock.ForegroundProperty, "AccentText");
            var label = new TextBlock { Text = item.Label, TextTrimming = TextTrimming.CharacterEllipsis };
            label.SetResourceReference(TextBlock.ForegroundProperty, "PaneText");
            Grid.SetColumn(label, 1);
            row.Children.Add(keyText);
            row.Children.Add(label);
            var option = new Border
            {
                // 行間を詰める。高さ20pxで14pxの文字と1.5pxの下線が収まる。
                Height = 20, Margin = new Thickness(0), Padding = new Thickness(10, 0, 10, 0),
                BorderThickness = new Thickness(0, 0, 0, 1.5), Cursor = Cursors.Hand, SnapsToDevicePixels = true, Child = row
            };
            option.MouseLeftButtonDown += (_, e) => { e.Handled = true; Confirm(_options.IndexOf(option)); };
            option.MouseEnter += (_, _) => { _selectedIndex = _options.IndexOf(option); ShowOptionsSelected(_options, _selectedIndex); };
            _options.Add(option);
            OptionsPanel.Children.Add(option);
        }
        ShowOptionsSelected(_options, _selectedIndex);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        ShowOptionsSelected(_options, _selectedIndex);
        Activate();
        Focus();
    }

    /// <summary>↑↓（Tab・Shift+Tab）で移動、Enter で決定、項目の選択キー（テンキーの数字も可）で即決する。</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.NormalizedKey();
        if (key is >= Key.NumPad0 and <= Key.NumPad9) key = Key.D0 + (key - Key.NumPad0);
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        switch (key)
        {
            case Key.Escape:
                e.Handled = true;
                DialogResult = false;
                Close();
                return;
            case Key.Enter:
                e.Handled = true;
                Confirm(_selectedIndex);
                return;
            case Key.Up:
            case Key.Tab when shift:
                e.Handled = true;
                Move(-1);
                return;
            case Key.Down:
            case Key.Tab:
                e.Handled = true;
                Move(1);
                return;
        }
        int index = _menu.Items.FindIndex(item => item.Key == key);
        if (index >= 0 && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
        {
            e.Handled = true;
            Confirm(index);
        }
    }

    private void Move(int delta)
    {
        if (_options.Count == 0) return;
        _selectedIndex = (_selectedIndex + delta + _options.Count) % _options.Count;
        ShowOptionsSelected(_options, _selectedIndex);
    }

    private void Confirm(int index)
    {
        if (index < 0 || index >= _menu.Items.Count) return;
        SelectedItem = _menu.Items[index];
        DialogResult = true;
        Close();
    }
}
