using System.IO;
using System.Windows.Controls;
using MirrorFlux.Controls;
using MirrorFlux.Services;

namespace MirrorFlux;

/// <summary>
/// 移動先のフォルダーまたはアーカイブのパスを直接入力するダイアログ。
/// </summary>
public partial class PathInputDialog : TextInputDialogWindow
{
    public string TargetPath { get; private set; } = "";

    protected override TextBox InputBox => PathTextBox;
    protected override TextBlock ErrorLabel => ErrorText;

    public PathInputDialog(string defaultPath = "")
    {
        InitializeComponent();
        if (!string.IsNullOrEmpty(defaultPath))
        {
            PathTextBox.Text = defaultPath;
        }
    }

    /// <summary>
    /// 入力したパスがフォルダー、対応アーカイブ、アーカイブ内のパスのどれかなら結果にして閉じる。
    /// </summary>
    protected override void Confirm()
    {
        // 空の入力は受け付けない。前後の空白と引用符は外す。
        var target = PathTextBox.Text.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(target))
        {
            ShowError("移動先のパスを入力してください。");
            return;
        }

        try
        {
            // 実在するフォルダーか、対応形式のアーカイブファイル（.zip、.lha など）なら、その中へ移動する。
            // \\server\share のようなUNCパスや [...] を含むパスもここで扱う。
            if (Directory.Exists(target) || (File.Exists(target) && ArchiveService.IsSupportedArchive(target)))
            {
                TargetPath = Path.GetFullPath(target);
                Accept();
                return;
            }

            // アーカイブ内のパス（例：C:\archive.zip\subfolder）なら、アーカイブ本体があるか確かめて移動する。
            if (ArchiveService.IsInsideArchive(target) &&
                ArchiveService.TrySplitArchivePath(target, out var arcFile, out _) &&
                File.Exists(arcFile))
            {
                TargetPath = target;
                Accept();
                return;
            }

            ShowError($"指定されたフォルダーまたはアーカイブが見つかりません:\n{target}");
        }
        catch (Exception ex)
        {
            ShowError($"パスの検証中にエラーが発生しました: {ex.Message}");
        }
    }
}
