using System.Text;

namespace MirrorFlux.Input;

/// <summary>引数の一部。IsVariable なら Text は小文字の変数名（例 stem、cursor.base）、そうでなければそのままの文字。</summary>
internal readonly record struct ExternalSegment(string Text, bool IsVariable);

/// <summary>外部実行の起動のしかた。Once はまとめて1回、EachFile は対象のファイルごとに1回ずつ順に起動する。</summary>
internal enum ExternalRunMode { Once, EachFile }

/// <summary>
/// INIに書いた外部プログラムのコマンド行を、実行ファイルと引数に分けたもの。
/// 引数では %markfiles・%files（ファイルの並び）、%path・%dir・%name・%stem・%ext・%base（対象ファイルごと）、
/// %cursor と %cursor.dir など（カーソル位置）、%otherdir・%otherbase（反対側のパネルのフォルダー）を使える。
/// </summary>
internal sealed record ExternalCommandTemplate(string Text, string Executable, IReadOnlyList<string> Arguments)
{
    /// <summary>引数1個をまるごと占め、ファイルの数だけの引数に広がる変数。</summary>
    internal static readonly string[] ListVariables = ["markfiles", "files"];
    /// <summary>ファイル名の部分を表す変数（%cursor.○○ でも使う）。</summary>
    internal static readonly string[] FileParts = ["path", "dir", "name", "stem", "ext", "base"];
    /// <summary>対象のファイルごとに値が変わる変数。1つでも使うと、ファイルごとに起動する。%otherbase は反対側のパネルのフォルダー＋拡張子なしの名前。</summary>
    internal static readonly string[] FileVariables = [.. FileParts, "otherbase"];
    /// <summary>カーソル位置の項目を表す変数。</summary>
    internal static readonly string[] CursorVariables = ["cursor", .. FileParts.Select(part => "cursor." + part)];
    /// <summary>反対側のパネルのフォルダーを使う変数。</summary>
    internal static readonly string[] OtherPaneVariables = ["otherdir", "otherbase"];
    // 長い名前から順に照合し、「%cursor.stem」を「%cursor」＋「.stem」と読まないようにする。
    private static readonly string[] AllVariables = [.. ListVariables.Concat(FileVariables).Concat(CursorVariables).Append("otherdir").OrderByDescending(name => name.Length)];

    internal static bool IsMarkedFiles(string value) => IsListVariable(value, out string name) && name == "markfiles";

    /// <summary>引数が %markfiles・%files（末尾の % は省略可）だけでできていれば、その名前を返す。</summary>
    internal static bool IsListVariable(string value, out string name)
    {
        name = "";
        if (!TrySplit(value, out var segments) || segments.Count != 1 || !segments[0].IsVariable || !ListVariables.Contains(segments[0].Text)) return false;
        name = segments[0].Text;
        return true;
    }

    /// <summary>
    /// 引数を文字と変数に分ける。変数は「%名前」「%名前%」「%{名前}」で書き、「%%」は「%」1文字を表す。
    /// 名前の直後に半角英数字か「_」が続くもの（%PATHEXT% など）は変数とせず、環境変数として後で展開する。{} の中の名前が不明なら失敗とする。
    /// </summary>
    internal static bool TrySplit(string value, out List<ExternalSegment> segments)
    {
        var parts = new List<ExternalSegment>();
        segments = parts;
        var literal = new StringBuilder();
        void Flush() { if (literal.Length > 0) { parts.Add(new(literal.ToString(), false)); literal.Clear(); } }
        for (int i = 0; i < value.Length;)
        {
            if (value[i] != '%') { literal.Append(value[i++]); continue; }
            // %% は % そのもの。
            if (i + 1 < value.Length && value[i + 1] == '%') { literal.Append('%'); i += 2; continue; }
            // %{名前} は区切りをはっきりさせる書き方。
            if (i + 1 < value.Length && value[i + 1] == '{')
            {
                int close = value.IndexOf('}', i + 2);
                if (close < 0) return false;
                string braced = value[(i + 2)..close].Trim().ToLowerInvariant();
                if (!AllVariables.Contains(braced)) return false;
                Flush();
                segments.Add(new(braced, true));
                i = close + 1;
                continue;
            }
            // 既知の名前のうち最も長いものと照合する。後ろに英数字が続けば別の名前（環境変数）とみなす。
            string? match = AllVariables.FirstOrDefault(name => string.Compare(value, i + 1, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
                (i + 1 + name.Length >= value.Length || !(char.IsAsciiLetterOrDigit(value[i + 1 + name.Length]) || value[i + 1 + name.Length] == '_')));
            if (match == null) { literal.Append('%'); i++; continue; }
            Flush();
            segments.Add(new(match, true));
            i += 1 + match.Length;
            // %名前% の閉じる % は読み飛ばす。
            if (i < value.Length && value[i] == '%') i++;
        }
        Flush();
        return true;
    }

    /// <summary>引数の変数から起動のしかたを決める。ファイルごとの変数があれば EachFile。</summary>
    internal ExternalRunMode RunMode => Arguments.Any(argument => TrySplit(argument, out var segments) && segments.Any(s => s.IsVariable && FileVariables.Contains(s.Text)))
        ? ExternalRunMode.EachFile : ExternalRunMode.Once;

    /// <summary>引数のどこかで、指定した変数（またはその仲間）を使っているか。</summary>
    internal bool Uses(Func<string, bool> predicate) =>
        Arguments.Any(argument => TrySplit(argument, out var segments) && segments.Any(s => s.IsVariable && predicate(s.Text)));

    /// <summary>
    /// コマンド行を引数に分解する。引用符と「\」の扱いはWindowsのコマンドライン規則に合わせ、行末の「;」「#」以降はコメントとして無視する。
    /// </summary>
    internal static bool TryParse(string text, out ExternalCommandTemplate? command)
    {
        command = null;
        var tokens = new List<string>();
        var token = new StringBuilder();
        bool quoted = false, started = false;
        int end = text.Length;
        for (int i = 0; i < text.Length;)
        {
            // 制御文字や改行を含む行は受け付けない。
            char c = text[i];
            if (c is '\0' or '\r' or '\n') return false;
            // 引用符の外の「;」と、行頭か空白の直後の「#」からはコメントとする。「;」の後にコメント以外が続く行は受け付けない。
            if (!quoted && (c == ';' || c == '#' && (i == 0 || char.IsWhiteSpace(text[i - 1]))))
            {
                if (c == ';')
                {
                    string rest = text[(i + 1)..].TrimStart();
                    if (rest.Length > 0 && !rest.StartsWith('#')) return false;
                }
                end = i;
                break;
            }
            // 引用符の外の空白で引数を区切る。
            if (!quoted && char.IsWhiteSpace(c))
            {
                if (started) { tokens.Add(token.ToString()); token.Clear(); started = false; }
                i++; continue;
            }
            started = true;
            // 引用符の直前の「\」は2個で1個になり、奇数個なら引用符そのものを表す。それ以外の「\」はそのまま。
            if (c == '\\')
            {
                int start = i;
                while (i < text.Length && text[i] == '\\') i++;
                int slashes = i - start;
                if (i < text.Length && text[i] == '"')
                {
                    token.Append('\\', slashes / 2);
                    if (slashes % 2 != 0) token.Append('"');
                    else quoted = !quoted;
                    i++;
                }
                else token.Append('\\', slashes);
                continue;
            }
            // 引用符は引用の開始・終了として扱い、他の文字は引数に加える。
            if (c == '"') quoted = !quoted;
            else token.Append(c);
            i++;
        }
        // 引用符が閉じていない行や、実行ファイルが空・「&」始まり・変数を含む行は受け付けない。
        if (quoted) return false;
        if (started) tokens.Add(token.ToString());
        if (tokens.Count == 0 || string.IsNullOrWhiteSpace(tokens[0]) || tokens[0].StartsWith('&') ||
            !TrySplit(tokens[0], out var executableSegments) || executableSegments.Any(s => s.IsVariable)) return false;
        // %markfiles・%files は引数1個分をまるごと占める場合だけ認める。ファイルの並びと、ファイルごとの変数は一緒に使えない。
        bool usesList = false, usesFile = false;
        foreach (string argument in tokens.Skip(1))
        {
            if (!TrySplit(argument, out var segments)) return false;
            bool hasList = segments.Any(s => s.IsVariable && ListVariables.Contains(s.Text));
            if (hasList && segments.Count != 1) return false;
            usesList |= hasList;
            usesFile |= segments.Any(s => s.IsVariable && FileVariables.Contains(s.Text));
        }
        if (usesList && usesFile) return false;
        command = new(text[..end].Trim(), tokens[0], tokens.Skip(1).ToArray());
        return true;
    }
}
