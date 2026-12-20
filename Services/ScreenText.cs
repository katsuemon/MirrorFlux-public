using System.Text;

namespace MirrorFlux.Services;

/// <summary>
/// 画面に出す文字列の整え。ファイル名などの元の値は変えず、表示するときだけ使う。
/// </summary>
public static class ScreenText
{
    /// <summary>
    /// 濁点・半濁点などが分かれた文字（Unicode の NFD。macOS で作られたファイル名に多い）を、
    /// 1文字にまとめた形（NFC）にする。一覧のフォントでは分かれた濁点が □ になるため。
    /// 対になっていないサロゲートなど正規化できない文字列は、そのまま返す。
    /// </summary>
    public static string Compose(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        try
        {
            return text.IsNormalized(NormalizationForm.FormC) ? text : text.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return text;
        }
    }
}
