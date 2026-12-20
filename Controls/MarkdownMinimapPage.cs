using System.Windows;
using System.Windows.Documents;

namespace MirrorFlux.Controls;

/// <summary>ミニマップに描く1行。Position は文書全体に対する縦の割合、Left は左端からの距離、Scale は本文の文字に対する大きさ。</summary>
internal readonly record struct MinimapLine(double Position, double Left, double Scale, string Text);

/// <summary>組版した文書の縮図。Rows は本文の行の高さで数えた文書の長さ。</summary>
internal sealed record MinimapPage(double Rows, IReadOnlyList<MinimapLine> Lines)
{
    /// <summary>
    /// Markdown 表示の文書から、折り返し後の行の位置と文字を集める。長い文書は maxLines を目安に間引く。
    /// offset と extent はスクロール位置と文書の高さ。文字の位置は画面の上端から測った値で返るため、offset を足して文書上の位置に直す。
    /// </summary>
    public static MinimapPage FromDocument(FlowDocument document, double offset, double extent, int maxLines)
    {
        double rows = RowsOf(document, extent);
        if (rows <= 0) return new(0, []);
        var paragraphs = new List<Paragraph>();
        Collect(document.Blocks, paragraphs);
        int paragraphStep = Math.Max(1, paragraphs.Count / Math.Max(1, maxLines));
        int lineStep = Math.Max(1, (int)(rows / Math.Max(1, maxLines)));
        var lines = new List<MinimapLine>();
        for (int i = 0; i < paragraphs.Count; i += paragraphStep)
        {
            var paragraph = paragraphs[i];
            TextPointer end = paragraph.ContentEnd;
            TextPointer? start = paragraph.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            while (start != null && start.CompareTo(end) < 0)
            {
                Rect place = start.GetCharacterRect(LogicalDirection.Forward);
                if (place.IsEmpty) break;
                TextPointer? next = start.GetLineStartPosition(1);
                TextPointer stop = next != null && next.CompareTo(end) < 0 ? next : end;
                string text = new TextRange(start, stop).Text.TrimEnd();
                if (text.Length > 0)
                    lines.Add(new((place.Y + offset) / extent, place.X, paragraph.FontSize / document.FontSize, text.Length > 110 ? text[..110] : text));
                next = lineStep == 1 ? next : start.GetLineStartPosition(lineStep);
                if (next == null || next.CompareTo(start) <= 0) break;
                start = next;
            }
        }
        double left = lines.Count == 0 ? 0 : lines.Min(line => line.Left);
        return new(rows, lines.ConvertAll(line => line with { Left = (line.Left - left) / document.FontSize }));
    }

    /// <summary>本文の行間（文字の1.5倍）で数えた文書の長さ。</summary>
    public static double RowsOf(FlowDocument document, double extent) => extent / (document.FontSize * 1.5);

    /// <summary>箇条書き・引用・表の中も含めて、段落を文書の順に集める。</summary>
    private static void Collect(IEnumerable<Block> blocks, List<Paragraph> target)
    {
        foreach (var block in blocks)
            switch (block)
            {
                case Paragraph paragraph: target.Add(paragraph); break;
                case Section section: Collect(section.Blocks, target); break;
                case List list: foreach (var item in list.ListItems) Collect(item.Blocks, target); break;
                case Table table:
                    foreach (var cell in table.RowGroups.SelectMany(group => group.Rows).SelectMany(row => row.Cells)) Collect(cell.Blocks, target);
                    break;
            }
    }
}
