using System.IO;
using System.Windows.Controls;
using MirrorFlux.Controls;

namespace MirrorFlux;

/// <summary>
/// 作成するフォルダーの名前を入力するダイアログ。
/// </summary>
public partial class MakeDirDialog : TextInputDialogWindow
{
    public string DirectoryName { get; private set; } = "";

    protected override TextBox InputBox => DirNameTextBox;
    protected override TextBlock ErrorLabel => ErrorText;

    public MakeDirDialog(string defaultName = "")
    {
        InitializeComponent();
        if (!string.IsNullOrEmpty(defaultName))
        {
            DirNameTextBox.Text = defaultName;
        }
    }

    /// <summary>
    /// フォルダー名を検査し、使える名前なら結果にしてダイアログを閉じる。
    /// </summary>
    protected override void Confirm()
    {
        // 空の名前と「.」「..」は受け付けない。
        var name = DirNameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowError("フォルダー名を入力してください。");
            return;
        }

        if (name is "." or "..")
        {
            ShowError("'.' または '..' はフォルダー名に使用できません。");
            return;
        }

        // Windowsでは末尾のピリオドと空白が落とされるため、先に除いてから検査する。
        name = name.TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowError("有効なフォルダー名を入力してください。");
            return;
        }

        // 名前に使えない文字を含むものは受け付けない。
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            ShowError("フォルダー名に使用できない文字が含まれています。");
            return;
        }

        DirectoryName = name;
        Accept();
    }
}
