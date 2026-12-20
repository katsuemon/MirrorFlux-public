# INI のキー名と命令の一覧

`mf.ini` の `>KEY_...` で使えるキー名と、画面ごと・拡張子設定で使える命令の一覧です。設定の書き方の概要は [README](../README.md#設定) を参照してください。

## 受け付けるキー名一覧

`>KEY_...` は押すキーの名前、右側の `&...;` が実行する命令です。たとえば次の行は、ファイル一覧でCtrl+EにWindows関連付けを割り当てます。

```ini
[keys.file]
>KEY_E  ---c  &extexecwin;  # Windowsの関連付けで開く(拡張子設定があればそれを優先)
```

表の同じ行に「/」で並べたキー名は、説明が「上・下」「左・右」などで区別している場合を除いて同じキーの別名です。別名で重複定義した場合も、同じキー・修飾の最後の行が優先されます。名前は大文字・小文字を区別しません。

### 英数字・移動・編集キー

| キー名 | 意味・条件 |
| :--- | :--- |
| `>KEY_A` ～ `>KEY_Z` | 英字キー。大文字・小文字は区別しない |
| `>KEY_0` ～ `>KEY_9` / `>KEY_D0` ～ `>KEY_D9` | 上段の数字キー。`KEY_D0`～`KEY_D9`も同じキー |
| `>KEY_F1` ～ `>KEY_F12` | ファイル一覧・全ビューアで受理。画面下部のFボタンも同じ割り当てを使用 |
| `>KEY_F13` ～ `>KEY_F24` | ファイル一覧でのみ受理。ビューアのキー設定では無効 |
| `>KEY_ENTER` / `>KEY_RETURN` / `>KEY_CR` | Enter |
| `>KEY_SPACE` / `>KEY_SPC` | Space |
| `>KEY_BS` / `>KEY_BACKSPACE` / `>KEY_BACK` | Backspace |
| `>KEY_TAB` | Tab |
| `>KEY_ESC` / `>KEY_ESCAPE` | Esc |
| `>KEY_UP` / `>KEY_DOWN` / `>KEY_LEFT` / `>KEY_RIGHT` | カーソルキーの上・下・左・右 |
| `>KEY_HOME` / `>KEY_CLR` | Home |
| `>KEY_END` / `>KEY_HELP` | End |
| `>KEY_PAGEUP` / `>KEY_PGUP` / `>KEY_ROLLUP` / `>KEY_PRIOR` | PageUp |
| `>KEY_PAGEDOWN` / `>KEY_PGDN` / `>KEY_ROLLDOWN` / `>KEY_NEXT` | PageDown |
| `>KEY_INS` / `>KEY_INSERT` | Insert |
| `>KEY_DEL` / `>KEY_DELETE` | Delete |
| `>KEY_CAPSLOCK` / `>KEY_CAPITAL` | Caps Lock |
| `>KEY_NUMLOCK` | Num Lock |
| `>KEY_SCROLL` | Scroll Lock |
| `>KEY_PAUSE` | Pause |
| `>KEY_PRINTSCREEN` / `>KEY_SNAPSHOT` | Print Screen |
| `>KEY_APPS` | アプリケーションキー |
| `>KEY_CLEAR` | Clear |

### テンキー・記号キー

記号キーはPLUS・MINUS・SLASHなどの名前で指定します。以前のキー名も読み込めますが、INI全体を書き出す場合は新しい名前を使用します。

| キー名 | 意味・条件 |
| :--- | :--- |
| `>KEY_NUMPAD0` ～ `>KEY_NUMPAD9` | テンキーの数字。上段の数字とは別に設定 |
| `>KEY_ADD` | テンキーの＋ |
| `>KEY_SUBTRACT` | テンキーの－。KEY_MINUSとは別 |
| `>KEY_MULTIPLY` | テンキーの＊ |
| `>KEY_DIVIDE` | テンキーの／ |
| `>KEY_DECIMAL` | テンキーの小数点 |
| `>KEY_SEPARATOR` | テンキーの区切りキー |
| `>KEY_MINUS` / `>KEY_-` | 通常キーボードのマイナス |
| `>KEY_PLUS` | 通常キーボードの＋／＝など、配列に応じたキー |
| `>KEY_COMMA` | カンマ |
| `>KEY_PERIOD` | ピリオド |
| `>KEY_SEMICOLON` | セミコロン系のキー（刻印は配列による） |
| `>KEY_SLASH` | スラッシュ／疑問符のキー |
| `>KEY_TILDE` | チルダ系のキー（刻印は配列による） |
| `>KEY_OPENBRACKET` | 開き括弧系のキー |
| `>KEY_PIPE` | 縦棒系のキー。KEY_BACKSLASHとは別のキー |
| `>KEY_CLOSEBRACKET` | 閉じ括弧系のキー |
| `>KEY_QUOTE` | 引用符系のキー（刻印は配列による） |
| `>KEY_LAYOUT8` | 配列固有の追加キー（対応するキーボードのみ） |
| `>KEY_BACKSLASH` / `>KEY_\` / `>KEY_YEN` | バックスラッシュ系のキー。KEY_PIPEとは別。円記号・バックスラッシュの刻印だけでは識別できないため配列に注意 |

### 修飾キー・ブラウザー・メディアキー

| キー名 | 意味・条件 |
| :--- | :--- |
| `>KEY_LEFTSHIFT` / `>KEY_RIGHTSHIFT` | 左／右Shift自体のキー名。同時押しは修飾欄のsを使う |
| `>KEY_LEFTCTRL` / `>KEY_RIGHTCTRL` | 左／右Ctrl自体のキー名。同時押しは修飾欄のcを使う |
| `>KEY_LEFTALT` / `>KEY_RIGHTALT` | 左／右Alt自体のキー名。同時押しは修飾欄のaを使う |
| `>KEY_LWIN` / `>KEY_RWIN` | 左／右Windowsキー名。Win同時押しを指定する修飾フラグは未対応 |
| `>KEY_BROWSERBACK` / `>KEY_BROWSERFORWARD` | ブラウザーの戻る／進む |
| `>KEY_BROWSERREFRESH` / `>KEY_BROWSERSTOP` | ブラウザーの更新／停止 |
| `>KEY_BROWSERSEARCH` / `>KEY_BROWSERFAVORITES` / `>KEY_BROWSERHOME` | ブラウザーの検索／お気に入り／ホーム |
| `>KEY_VOLUMEMUTE` / `>KEY_VOLUMEDOWN` / `>KEY_VOLUMEUP` | 音量関連の物理キー名。実行する動作は右辺の命令で指定 |
| `>KEY_MEDIANEXTTRACK` / `>KEY_MEDIAPREVIOUSTRACK` | メディアの次トラック／前トラック |
| `>KEY_MEDIASTOP` / `>KEY_MEDIAPLAYPAUSE` | メディアの停止／再生・一時停止 |
| `>KEY_LAUNCHMAIL` / `>KEY_SELECTMEDIA` | メール起動／メディア選択キー |
| `>KEY_LAUNCHAPPLICATION1` / `>KEY_LAUNCHAPPLICATION2` | アプリケーション起動キー1／2 |
| `>KEY_SLEEP` | スリープキー |

### IME・特殊配列・予約名

| キー名 | 意味・条件 |
| :--- | :--- |
| `>KEY_KANAMODE` / `>KEY_HANGULMODE` | かな／ハングルモード |
| `>KEY_KANJIMODE` / `>KEY_HANJAMODE` | 漢字／ハンジャモード |
| `>KEY_IMECONVERT` / `>KEY_IMENONCONVERT` | 変換／無変換 |
| `>KEY_IMEACCEPT` / `>KEY_IMEMODECHANGE` | IMEの確定／モード変更 |
| `>KEY_JUNJAMODE` / `>KEY_FINALMODE` | IMEのJunja／Finalモード |
| `>KEY_DBEALPHANUMERIC` / `>KEY_DBEHIRAGANA` / `>KEY_DBEKATAKANA` | IMEの英数字／ひらがな／カタカナ |
| `>KEY_DBESBCSCHAR` / `>KEY_DBEDBCSCHAR` | IMEの半角／全角文字モード |
| `>KEY_DBEROMAN` / `>KEY_DBENOROMAN` | IMEのローマ字／非ローマ字モード |
| `>KEY_DBECODEINPUT` / `>KEY_DBENOCODEINPUT` | IMEのコード入力／解除 |
| `>KEY_DBEDETERMINESTRING` / `>KEY_DBEFLUSHSTRING` | IMEの文字列確定／フラッシュ |
| `>KEY_DBEENTERDIALOGCONVERSIONMODE` / `>KEY_DBEENTERIMECONFIGUREMODE` / `>KEY_DBEENTERWORDREGISTERMODE` | IMEの変換ダイアログ／設定／単語登録モード |
| `>KEY_ABNTC1` / `>KEY_ABNTC2` | ブラジル配列のキー |
| `>KEY_CANCEL` / `>KEY_LINEFEED` / `>KEY_SELECT` / `>KEY_PRINT` / `>KEY_EXECUTE` | 特殊キーボードのCancel／改行／選択／印刷／実行 |
| `>KEY_ATTN` / `>KEY_CRSEL` / `>KEY_EXSEL` / `>KEY_ERASEEOF` / `>KEY_PLAY` / `>KEY_ZOOM` / `>KEY_PA1` | 特殊キーボードのATTN／CRSEL／EXSEL／Erase EOF／Play／Zoom／PA1 |
| `>KEY_LAYOUTATTN` / `>KEY_LAYOUTAUTO` / `>KEY_BACKTAB` / `>KEY_LAYOUTCLEAR` / `>KEY_LAYOUTCOPY` / `>KEY_LAYOUTENLW` / `>KEY_LAYOUTFINISH` | 配列固有の特殊キー。通常のATTNやCLEAR等とは別 |
| `>KEY_NONAME` | 予約されたキー名。通常の割り当てには使用しない |
| `>KEY_SYSTEM` / `>KEY_IMEPROCESSED` | 割り当て先には使えない |
| `>KEY_DEADCHARPROCESSED` | 割り当て先には使えない |

### 修飾フラグ

| フラグ | 同時押し |
| :--- | :--- |
| `----` | なし |
| `-s--` | Shift |
| `--a-` | Alt |
| `---c` | Ctrl |
| `-sa-` | Shift+Alt |
| `-s-c` | Shift+Ctrl |
| `--ac` | Alt+Ctrl |
| `-sac` | Shift+Alt+Ctrl |

修飾は左右を区別しません。キー名は文字の刻印ではなくキー入力を指定するため、たとえばShift+1は `>KEY_1 -s-- ...` と書きます。`>KEY_!` のような記号そのものの指定はできません（マイナスとバックスラッシュには表の専用別名があります）。

### 受理・入力の制限

- `>KEY_NONE`、`>KEY_F0`、未知のキー名は無効です。`>KEY_CTRL` / `>KEY_SHIFT` / `>KEY_ALT` はキー名としては使わず、同時押しを修飾欄に書きます。
- 表にあるキー名でも、Windows・IMEが先に使うキーや、キーボードにないキーは使えない場合があります。
- F13～F24はファイル一覧のみです。ビューアにはF1～F12を使います。ダイアログや検索・移動入力欄の固定キーは、この設定表では変更しません。
- 上段数字の`KEY_0`～`KEY_9`とテンキーの`KEY_NUMPAD0`～`KEY_NUMPAD9`、通常マイナスとテンキーマイナス、`KEY_PIPE`と`KEY_BACKSLASH`は別設定です。
- 修飾欄はs/a/c（大文字も可）とハイフン・アンダースコアだけを受け付けます。順不同でも読めますが、表の4文字形式を推奨します。

## 画面別のINI命令表

命令は `>KEY_キー名 フラグ &命令;` と書き、下表のセクションに置きます。命令名は表に載っている正規名だけを受け付け、別名は使用できません。一般キーとF1～F12で同じ命令を使えます。キーと修飾が一致する最後の定義が有効です。未定義キーは補完せず、全画面共通の `&none;` は何もしません。表示名の `%...fnXX` はボタンの文字だけを変え、命令の割り当ては変えません。

サウンドバーは `[keys.file]`、画像とPDFは共通の `[keys.image]` です。以下は現在の命令一覧です。初期キーは [mf.default.ini](../mf.default.ini) を参照してください。ダイアログや検索・移動入力欄の固定操作はこの表の対象外です。

<details>
<summary>ファイル一覧 — [keys.file]</summary>

ファイル操作は選択中のペインを対象にします。内蔵命令は `&parentleft;&paneleft;` のように連続指定できます。外部アプリを起動する場合は、内蔵命令の代わりに実行ファイルと引数を書きます（書き方・変数・外部実行メニューは [file-list.md](file-list.md#キーから外部アプリを起動する) を参照）。

| 命令 | 動作・条件 |
| :--- | :--- |
| `&moveup;` | カーソルを上へ |
| `&movedown;` | カーソルを下へ |
| `&movepageup;` | 前ページへ（現在は17項目分） |
| `&movepagedown;` | 次ページへ（現在は17項目分） |
| `&movehome;` | 一覧の先頭へ |
| `&moveend;` | 一覧の末尾へ |
| `&switchpane;` | 左右ペインを切り替え |
| `&paneleft;` | 左ペインに切り替え |
| `&paneright;` | 右ペインに切り替え |
| `&parent;` | 親フォルダーへ |
| `&archiveopen;` | フォルダー・アーカイブ内を表示。通常ファイルは選択情報の表示のみ |
| `&parentleft;` | 左ペイン操作中だけ親フォルダーへ |
| `&parentright;` | 右ペイン操作中だけ親フォルダーへ |
| `&help;` | 操作ヘルプを表示 |
| `&mark;` | 選択項目のマーク切替 |
| `&markall;` | 表示中の全項目をマーク（親フォルダー項目を除く） |
| `&markclear;` | マークをすべて解除 |
| `&incrimentalsearch;` | 一覧を絞り込み |
| `&archive;` | マーク項目からアーカイブ作成 |
| `&view;` | 種類に応じたビューアで表示（動画設定→対応音楽→PDF→画像→テキスト/HEXの順に判定） |
| `&refresh;` | 一覧を再読み込み |
| `&filerename;` | 名前・属性・更新日時を変更 |
| `&textviewer;` | テキストビューアで開く |
| `&hexviewer;` | HEXビューアで開く |
| `&videoviewer;` | 動画ビューアで開く |
| `&graphicviewer;` | 画像ビューアで開く |
| `&vgmplayer;` | サウンドビューアで開く（再生中の対応曲を優先）。一般の音声形式はサウンドバーを使用 |
| `&miniplayer;` | サウンドバーで再生 |
| `&extexec;` | フォルダーへ移動／拡張子と修飾に合う設定で開く。未登録は案内のみ |
| `&extexecwin;` | Windowsの関連付けで開く(拡張子設定があればそれを優先)。フォルダーはエクスプローラーで開く |
| `&filecopy;` | 対向ペインへコピー |
| `&filecopycheck;` | 確認してコピー |
| `&filemove;` | 対向ペインへ移動 |
| `&filemovecheck;` | 確認して移動 |
| `&exit;` | アプリを終了 |
| `&drive;` | ドライブを選択 |
| `&mkdir;` | フォルダーを作成 |
| `&filedelete;` | ファイル・フォルダーを削除 |
| `&sort;` | 並び順を変更 |
| `&pdfviewer;` | PDFビューアで開く |
| `&samepath;` | 反対側ペインを同じフォルダーにする |
| `&jumplist;` | ジャンプリストを開く |
| `&chdir;` | パスを指定して移動 |
| `&opcancel;` | 実行中のファイル操作を中止 |
| `&loglevel;` | ログレベルを切り替え（Shift付きは逆順） |
| `&menu 名前;` | `[menu.名前]` の外部実行メニューを開く（[file-list.md](file-list.md#外部実行メニュー)） |

</details>

<details>
<summary>サウンドバー — [keys.file]</summary>

サウンドバーが表示され、曲を再生中または一時停止中のときに有効です。停止後は `&miniplayer;` で選択曲を再生します。曲番号は1ファイル内のサブソングで、複数曲がある対応形式のみ有効です。音量は音楽プレイヤー間で共有し、Windows本体・NanoDriveの音量は変えません。

| 命令 | 動作・条件 |
| :--- | :--- |
| `&volumeup;` | PC出力の再生音量を5ポイント上げる（0～100） |
| `&volumedown;` | PC出力の再生音量を5ポイント下げる（0～100） |
| `&soundpause;` | 再生中の曲を一時停止／再開 |
| `&soundstop;` | 再生を停止 |
| `&soundexpand;` | サウンドビューアを開く |
| `&soundprevious;` | 前の曲番号 |
| `&soundnext;` | 次の曲番号 |
| `&soundbackward;` | 5秒戻る（長さが分かるシーク対応曲のみ） |
| `&soundforward;` | 5秒進む（長さが分かるシーク対応曲のみ） |

</details>

<details>
<summary>テキストビューア — [keys.text]</summary>

移動命令は本文を対象にし、`select...` は範囲選択を伴います。`linestart` / `lineend` は行頭・行末、`filestart` / `fileend` はファイル全体の先頭・末尾です。Markdown表示中は、表示を保ったまま本文をスクロールします。

| 命令 | 動作・条件 |
| :--- | :--- |
| `&moveup;` | 上へ移動 |
| `&selectup;` | 上へ範囲選択 |
| `&movedown;` | 下へ移動 |
| `&selectdown;` | 下へ範囲選択 |
| `&moveleft;` | 左へ移動 |
| `&selectleft;` | 左へ範囲選択 |
| `&moveright;` | 右へ移動 |
| `&selectright;` | 右へ範囲選択 |
| `&movepageup;` | 前ページへ移動 |
| `&selectpageup;` | 前ページへ範囲選択 |
| `&movepagedown;` | 次ページへ移動 |
| `&selectpagedown;` | 次ページへ範囲選択 |
| `&linestart;` | 行頭へ移動 |
| `&selectlinestart;` | 行頭へ範囲選択 |
| `&lineend;` | 行末へ移動 |
| `&selectlineend;` | 行末へ範囲選択 |
| `&filestart;` | ファイルの先頭へ移動 |
| `&selectfilestart;` | ファイルの先頭へ範囲選択 |
| `&fileend;` | ファイルの末尾へ移動 |
| `&selectfileend;` | ファイルの末尾へ範囲選択 |
| `&movewordleft;` | 前の単語へ移動 |
| `&selectwordleft;` | 前の単語へ範囲選択 |
| `&movewordright;` | 次の単語へ移動 |
| `&selectwordright;` | 次の単語へ範囲選択 |
| `&selectall;` | 全範囲を選択 |
| `&associated;` | Windowsの関連付けで開く |
| `&markdown;` | .mdファイルのMarkdown表示を切り替え |
| `&copy;` | 選択範囲をコピー（未選択なら現在行） |
| `&help;` | 操作ヘルプを表示 |
| `&search;` | 検索欄を開く |
| `&findnext;` | 次の検索一致へ |
| `&findprevious;` | 前の検索一致へ |
| `&encoding;` | 文字コードを切り替え |
| `&hex;` | HEX表示へ切り替え |
| `&jump;` | 行番号を指定して移動 |
| `&linenumbers;` | 行番号の表示を切り替え |
| `&reload;` | 再読み込み |
| `&wrap;` | 折り返しを切り替え |
| `&minimap;` | ミニマップを切り替え |
| `&close;` | ビューアを閉じる |
| `&follow;` | ファイル末尾への追従を切り替え |
| `&regex;` | 正規表現検索を切り替え |
| `&matchcase;` | 大文字・小文字の区別を切り替え |
| `&previousfile;` | 前のファイルを開く |
| `&nextfile;` | 次のファイルを開く |
| `&syntax;` | 構文ハイライトを切り替え |

</details>

<details>
<summary>HEXビューア — [keys.hex]</summary>

移動はバイト単位です。`movewordleft` / `movewordright` と対応する選択命令も受け付けますが、HEXでは1バイト移動になります。`markdown` は.mdファイルの場合にテキスト側のMarkdown表示へ切り替えます。

| 命令 | 動作・条件 |
| :--- | :--- |
| `&moveup;` | 上へ移動 |
| `&selectup;` | 上へ範囲選択 |
| `&movedown;` | 下へ移動 |
| `&selectdown;` | 下へ範囲選択 |
| `&moveleft;` | 左へ移動 |
| `&selectleft;` | 左へ範囲選択 |
| `&moveright;` | 右へ移動 |
| `&selectright;` | 右へ範囲選択 |
| `&movepageup;` | 前ページへ移動 |
| `&selectpageup;` | 前ページへ範囲選択 |
| `&movepagedown;` | 次ページへ移動 |
| `&selectpagedown;` | 次ページへ範囲選択 |
| `&linestart;` | 行頭へ移動 |
| `&selectlinestart;` | 行頭へ範囲選択 |
| `&lineend;` | 行末へ移動 |
| `&selectlineend;` | 行末へ範囲選択 |
| `&filestart;` | ファイルの先頭へ移動 |
| `&selectfilestart;` | ファイルの先頭へ範囲選択 |
| `&fileend;` | ファイルの末尾へ移動 |
| `&selectfileend;` | ファイルの末尾へ範囲選択 |
| `&movewordleft;` | 1バイト左へ移動 |
| `&selectwordleft;` | 1バイト左へ範囲選択 |
| `&movewordright;` | 1バイト右へ移動 |
| `&selectwordright;` | 1バイト右へ範囲選択 |
| `&selectall;` | 全範囲を選択 |
| `&associated;` | Windowsの関連付けで開く |
| `&markdown;` | .mdファイルのMarkdown表示を切り替え |
| `&copy;` | 最後にクリックした列の形式でコピー（16進／Latin1） |
| `&help;` | 操作ヘルプを表示 |
| `&search;` | 検索欄を開く |
| `&findnext;` | 次の検索一致へ |
| `&findprevious;` | 前の検索一致へ |
| `&encoding;` | 文字コードを切り替え |
| `&text;` | テキスト表示へ切り替え |
| `&jump;` | アドレスを指定して移動 |
| `&reload;` | 再読み込み |
| `&minimap;` | ミニマップを切り替え |
| `&close;` | ビューアを閉じる |
| `&follow;` | ファイル末尾への追従を切り替え |
| `&bytesearch;` | 文字列検索／16進バイト列検索を切り替え |
| `&rowwidth;` | 1行のバイト数を8→16→32で切り替え |
| `&endian;` | 下部の数値解釈をLE／BEで切り替え（データは不変） |
| `&copybytes;` | 選択範囲を16進バイト列でコピー |
| `&copytext;` | 選択範囲をLatin1の文字列でコピー |

</details>

<details>
<summary>画像・PDFビューア — [keys.image]</summary>

画像の前後移動は同じフォルダーの画像（AIはアートボードを先に移動）、PDFでは文書内のページです。画像は前後の端で循環し、PDFは端で停止します。`editor` は画像専用で、PDFでは何もしません。回転・反転は表示だけを変えます。

| 命令 | 動作・条件 |
| :--- | :--- |
| `&help;` | 操作ヘルプを表示 |
| `&fit;` | 全体フィット／等倍を切り替え |
| `&previous;` | 前の画像・ページへ |
| `&next;` | 次の画像・ページへ |
| `&fitwidth;` | 横幅に合わせる |
| `&flip;` | 左右反転 |
| `&rotate;` | 90度右に回転 |
| `&background;` | 背景を切り替え |
| `&reload;` | 再読み込み（PDFは先頭ページへ） |
| `&associated;` | Windowsの関連付けで開く |
| `&zoomin;` | 拡大 |
| `&close;` | ビューアを閉じる |
| `&zoomout;` | 縮小 |
| `&fitwindow;` | ウィンドウ全体に合わせる |
| `&actualsize;` | 等倍で表示 |
| `&first;` | 画像一覧の先頭／PDFの先頭ページへ |
| `&last;` | 画像一覧の末尾／PDFの最終ページへ |
| `&panleft;` | 表示範囲を左へ（画像は右へ移動） |
| `&panright;` | 表示範囲を右へ（画像は左へ移動） |
| `&panup;` | 表示範囲を上へ（画像は下へ移動） |
| `&pandown;` | 表示範囲を下へ（画像は上へ移動） |
| `&editor;` | 指定エディタへ画像を渡す（PDFでは無効） |

</details>

<details>
<summary>サウンドビューア — [keys.music]</summary>

曲番号はファイル内のサブソング、前曲・次曲はファイルの移動です。シーク・消音・レジスタは再生形式や音源の対応に依存します。音量はPC出力のみです。閉じても再生はサウンドバーで続きます。

| 命令 | 動作・条件 |
| :--- | :--- |
| `&help;` | 操作ヘルプを表示 |
| `&playpause;` | 再生／一時停止／再開（停止中は選択項目を開く） |
| `&previous;` | 前の曲へ |
| `&next;` | 次の曲へ（シャッフル有効時はランダム） |
| `&playall;` | 連続再生を切り替え（停止中は再生操作も必要） |
| `&repeat;` | リピートを切り替え |
| `&shuffle;` | シャッフルを切り替え |
| `&stop;` | 再生を停止 |
| `&loops;` | ループ設定を無制限→1回→2回で切り替え |
| `&forward;` | 5秒進む（シーク対応曲のみ） |
| `&registers;` | 表示するレジスタバンクを次へ切り替え |
| `&close;` | ビューアを閉じる（再生はサウンドバーで継続） |
| `&titles;` | 曲名／ファイル名表示を切り替え |
| `&volumeup;` | 音量を5ポイント上げる（0～100） |
| `&volumedown;` | 音量を5ポイント下げる（0～100） |
| `&backward;` | 5秒戻る（シーク対応曲のみ） |
| `&playselected;` | 選択曲を再生／選択フォルダーへ移動 |
| `&parent;` | 親フォルダーへ |
| `&drive;` | ドライブを選択 |
| `&moveup;` | 上へ移動 |
| `&movedown;` | 下へ移動 |
| `&pageup;` | 一覧の前ページへ |
| `&pagedown;` | 一覧の次ページへ |
| `&previoussubsong;` | 前の曲番号（端で循環、対応形式のみ） |
| `&nextsubsong;` | 次の曲番号（端で循環、対応形式のみ） |
| `&keyboardup;` | 表示チャンネルを12個分上へ |
| `&keyboarddown;` | 表示チャンネルを12個分下へ |
| `&mute01;` | 表示CH01消音切替 |
| `&mute02;` | 表示CH02消音切替 |
| `&mute03;` | 表示CH03消音切替 |
| `&mute04;` | 表示CH04消音切替 |
| `&mute05;` | 表示CH05消音切替 |
| `&mute06;` | 表示CH06消音切替 |
| `&mute07;` | 表示CH07消音切替 |
| `&mute08;` | 表示CH08消音切替 |
| `&mute09;` | 表示CH09消音切替 |
| `&mute10;` | 表示CH10消音切替 |
| `&mute11;` | 表示CH11消音切替 |
| `&mute12;` | 表示CH12消音切替 |
| `&mute13;` | 表示CH13消音切替 |
| `&mute14;` | 表示CH14消音切替 |
| `&mute15;` | 表示CH15消音切替 |
| `&mute16;` | 表示CH16消音切替 |

</details>

<details>
<summary>動画ビューア — [keys.video]</summary>

Windowsの再生機能で開ける動画が対象です。シークは読み込み後、長さを取得できた動画で有効です。音量はこの動画だけに適用し、音楽プレイヤーの音量とは独立しています。

| 命令 | 動作・条件 |
| :--- | :--- |
| `&help;` | 操作ヘルプを表示 |
| `&playpause;` | 再生／一時停止 |
| `&backward1;` | 1秒戻る |
| `&forward1;` | 1秒進む |
| `&backward;` | 10秒戻る |
| `&forward;` | 10秒進む |
| `&volumedown;` | 音量を5ポイント下げる（0～100） |
| `&volumeup;` | 音量を5ポイント上げる（0～100） |
| `&mute;` | 消音を切り替え |
| `&stop;` | 停止して先頭へ戻す |
| `&beginning;` | 再生位置を先頭へ |
| `&close;` | ビューアを閉じる |

</details>

## 拡張子設定で使える命令

`[extensions]` に `.拡張子 フラグ &命令;` の形で書きます。フラグを省いた `.txt &textviewer;` は通常（`----`）です。1行には表に載っている正規の命令名を1つだけ書き、拡張子と修飾キーが一致する最後の定義を使います。命令の別名は受け付けません。大文字・小文字は区別しません。

```ini
[extensions]
.txt  ----  &textviewer;   # 通常のEnterでテキスト表示
.txt  -s--  &extexecwin;   # Shift+EnterでWindowsの関連付けを直接実行
.vgm  ----  &miniplayer;   # 通常のEnterでサウンドバー再生
.vgm  -s--  &vgmplayer;    # Shift+Enterでサウンドビューア
.zip  ----  &archiveopen;  # アーカイブ内を表示
.log  -s--  &none;         # Shift+Enterでは開かない
```

この例のEnter／Shift+Enterは、初期INIのキー割り当てを使う場合です。別のキーに `&extexec;` / `&extexecwin;` を割り当てた場合は、そのキーの修飾に一致する拡張子設定を参照します。Shift定義がないときに通常定義を代用することはありません。

### ファイルを開く命令

| 命令 | 動作 |
| :--- | :--- |
| `&textviewer;` | テキストビューアで開く |
| `&hexviewer;` | HEXビューアで開く |
| `&graphicviewer;` | 画像ビューアで開く |
| `&pdfviewer;` | PDFビューアで開く |
| `&videoviewer;` | 動画ビューアで開く |
| `&vgmplayer;` | サウンドビューアで開く（再生中の対応曲を優先）。一般の音声形式はサウンドバーを使用 |
| `&miniplayer;` | サウンドバーで再生 |
| `&archiveopen;` | 対応アーカイブの中を表示。通常ファイルは選択情報の表示のみ |
| `&view;` | 種類に応じたビューアで表示 |
| `&extexecwin;` | Windowsの関連付けで直接開く。キー割り当てに書いた場合と異なり、拡張子設定の再検索はしない |
| `&none;` | 何もしない。Windowsの関連付けにも渡さない |

### その他に受け付ける命令

拡張子行にも以下のファイラー命令を書けます。実行対象は各命令の通常の対象（選択項目・マーク項目・操作中のペインなど）です。同じ拡張子のファイルだけを一括処理する機能ではありません。サウンドバーの命令は、バーの表示・再生状態など、画面別命令表に記載した条件で動作します。

<details>
<summary>その他の拡張子命令一覧</summary>

| 命令 | 動作 |
| :--- | :--- |
| `&moveup;` | カーソルを上へ |
| `&movedown;` | カーソルを下へ |
| `&movepageup;` | 前ページへ |
| `&movepagedown;` | 次ページへ |
| `&movehome;` | 一覧の先頭へ |
| `&moveend;` | 一覧の末尾へ |
| `&switchpane;` | 左右ペインを切り替え |
| `&paneleft;` | 左ペインに切り替え |
| `&paneright;` | 右ペインに切り替え |
| `&parent;` | 親フォルダーへ |
| `&parentleft;` | 左ペイン操作中だけ親フォルダーへ |
| `&parentright;` | 右ペイン操作中だけ親フォルダーへ |
| `&help;` | 操作ヘルプを表示 |
| `&mark;` | 選択項目のマーク切替 |
| `&markall;` | 表示中の全項目をマーク |
| `&markclear;` | マークをすべて解除 |
| `&incrimentalsearch;` | 一覧を絞り込み |
| `&archive;` | マーク項目からアーカイブ作成 |
| `&refresh;` | 一覧を再読み込み |
| `&filerename;` | 名前・属性・更新日時を変更 |
| `&volumeup;` | PC出力の再生音量を5ポイント上げる（0～100） |
| `&volumedown;` | PC出力の再生音量を5ポイント下げる（0～100） |
| `&soundpause;` | 再生中の曲を一時停止／再開 |
| `&soundstop;` | 再生を停止 |
| `&soundexpand;` | サウンドビューアを開く |
| `&soundprevious;` | 前の曲番号 |
| `&soundnext;` | 次の曲番号 |
| `&soundbackward;` | 5秒戻る（長さが分かるシーク対応曲のみ） |
| `&soundforward;` | 5秒進む（長さが分かるシーク対応曲のみ） |
| `&filecopy;` | 対向ペインへコピー |
| `&filecopycheck;` | 確認してコピー |
| `&filemove;` | 対向ペインへ移動 |
| `&filemovecheck;` | 確認して移動 |
| `&exit;` | アプリを終了 |
| `&drive;` | ドライブを選択 |
| `&mkdir;` | フォルダーを作成 |
| `&filedelete;` | ファイル・フォルダーを削除 |
| `&sort;` | 並び順を変更 |
| `&samepath;` | 反対側ペインを同じフォルダーにする |
| `&jumplist;` | ジャンプリストを開く |
| `&chdir;` | パスを指定して移動 |
| `&opcancel;` | 実行中のファイル操作を中止 |
| `&loglevel;` | ログレベルを切り替え（Shift付きは逆順） |
| `&menu 名前;` | `[menu.名前]` の外部実行メニューを開く（[file-list.md](file-list.md#外部実行メニュー)） |

</details>

### 拡張子設定の制限

| 指定・条件 | 扱い |
| :--- | :--- |
| `&extexec;` | 使えない（実行すると案内を表示）。開くビューアなどを直接指定する |
| 外部EXEのパス・複数命令 | 拡張子行では使えない。外部EXEはファイル一覧の `>KEY_...` に設定する |
| ビューア内部の命令 | 画面別の命令表にある `&close;` / `&fit;` 等は拡張子行では使えない。同じ綴りがファイラーにもある場合はファイラー側の意味になる |
| ワイルドカード・複合拡張子 | ワイルドカードは使えない。ファイル名の最後の拡張子で判断するので、`sample.tar.gz` は `.gz` を設定する |
| 拡張子未登録 | キーの `&extexec;` では案内のみ、`&extexecwin;` ではWindowsで開く |
| `&none;` を登録済み | 未登録とは異なり、開く操作を明示的に無効にする |
| フォルダー | 拡張子設定を使わない。キーの `&extexec;` は中へ移動、`&extexecwin;` はエクスプローラーで開く |

拡張子行の `#` 以降はコメントです。登録によってコーデックや未対応形式の読み込み機能が追加されるわけではありません。

