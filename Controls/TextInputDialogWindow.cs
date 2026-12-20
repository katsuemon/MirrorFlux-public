using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace MirrorFlux.Controls;

/// <summary>
/// 入力欄が1つのダイアログの共通部分（フォルダー作成・パス入力）。
/// 表示時に入力欄へフォーカスして全選択し、入力を直し始めたらエラー表示を消す。Enter で Confirm、Esc で中止する。
/// Enter は e.Key で見るので、IME の変換を確定する Enter（ImeProcessed）では決定しない。
/// </summary>
public abstract class TextInputDialogWindow : RetroDialogWindow
{
    /// <summary>入力欄。</summary>
    protected abstract TextBox InputBox { get; }
    /// <summary>エラーの表示欄。</summary>
    protected abstract TextBlock ErrorLabel { get; }
    /// <summary>入力を検査し、使えるなら結果を記録して Accept を呼ぶ。だめなら ShowError を呼ぶ。</summary>
    protected abstract void Confirm();

    protected TextInputDialogWindow()
    {
        Loaded += OnInputDialogLoaded;
    }

    /// <summary>
    /// 入力欄にフォーカスして全選択する。表示直後にフォーカスが外れることがあるため、入力処理の順番でもう一度合わせる。
    /// </summary>
    private void OnInputDialogLoaded(object sender, RoutedEventArgs e)
    {
        InputBox.TextChanged += (_, _) =>
        {
            if (ErrorLabel.Visibility == Visibility.Visible) ErrorLabel.Visibility = Visibility.Collapsed;
        };
        FocusInput(selectAll: true);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => FocusInput(selectAll: true));
    }

    private void FocusInput(bool selectAll)
    {
        Activate();
        InputBox.Focus();
        Keyboard.Focus(InputBox);
        if (selectAll) InputBox.SelectAll();
    }

    /// <summary>Enter で決定する。Esc は基底のダイアログが中止として閉じる。</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Confirm();
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    /// <summary>エラーを表示して入力欄へ戻す。</summary>
    protected void ShowError(string message)
    {
        ErrorLabel.Text = message;
        ErrorLabel.Visibility = Visibility.Visible;
        InputBox.Focus();
        Keyboard.Focus(InputBox);
    }

    /// <summary>決定してダイアログを閉じる。</summary>
    protected void Accept()
    {
        DialogResult = true;
        Close();
    }
}
