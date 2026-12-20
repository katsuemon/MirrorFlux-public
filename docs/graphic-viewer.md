# 画像・PDFビューア

画像ファイルを全画面で表示し、拡大・縮小・回転・左右反転・背景の切替をしながら、同じフォルダーの画像を順にめくって見られます。
通常のフォルダーとアーカイブの中の両方が対象です。PDF互換で保存した Adobe Illustrator（.ai）も表示できます。

## 対応形式

| 形式 | 拡張子 | 表示 |
| :--- | :--- | :--- |
| PNG・JPEG・BMP・ICO・TIFF・JPEG XR | .png / .jpg / .jpeg / .bmp / .ico / .tif / .tiff / .wdp / .jxr | そのまま表示 |
| PSD・PSB | .psd / .psb | 保存済みの合成画像を表示。なければレイヤーを合成 |
| CLIP STUDIO PAINT | .clip | 保存済みのキャンバス画像を表示 |
| PaintTool SAI・SAI2 | .sai / .sai2 | レイヤーを合成して表示 |
| DDS・EXR・JNG | .dds / .exr / .jng | そのまま表示 |
| GIF・WebP | .gif / .webp | 静止画。アニメーションは先頭の1枚 |
| HEIC・HEIF | .heic / .heif | 多くのファイルで Windows の拡張機能が必要（後述） |
| AVIF | .avif | Windows の拡張機能が必要（後述） |
| 電子書籍・コミック | .epub / .cbz / .cbr / .cb7 | 内部の画像をページ順に表示 |
| MAG・MKI・Pi・Q4・PIC2・X68000 PIC | .mag / .mki / .pi / .q4 / .p2 / .pic | そのまま表示 |
| PlayStation TIM・PlayStation 2 TIM2 | .tim / .tm2 / .tim2 | 先頭の画像を表示 |
| Adobe Illustrator | .ai | PDF互換で保存したものを表示（後述） |

- HEIC/HEIF の多くは、Windows の「HEIF 画像拡張機能」と「HEVC ビデオ拡張機能」が必要です。AVIF には「AV1 ビデオ拡張機能」と「HEIF 画像拡張機能」が必要です。MirrorFlux がこれらをインストールすることはありません。
- MAG と Pi の縦長のドットの画像は、縦に2倍にして表示します。X68000 の PIC と PIC2 は引き伸ばさず、ドットをそのまま表示します。PIC2 の256色の画像は表示できません。
- CMYK の PSD/PSB は、画面用の色に変換して表示します。
- CLIP STUDIO PAINT のファイルにキャンバス画像が入っていないときは表示できません。
- 読み込めない画像は、ビューア内に「画像を読み込めませんでした」と理由を表示します。

## 起動と拡張子設定

ファイル一覧で `G`（`&graphicviewer;`）を押すと、カーソル位置のファイルを画像ビューアで開きます。
Enter は `[extensions]` セクションの設定に従い、標準では次の拡張子を画像ビューアで開きます。

.ai / .avif / .bmp / .cb7 / .cbr / .cbz / .clip / .dds / .epub / .exr / .gif / .heic / .heif / .ico / .jng / .jpeg / .jpg / .jxr / .mag / .mki / .p2 / .pi / .pic / .png / .psb / .psd / .q4 / .sai / .sai2 / .tif / .tiff / .tim / .tim2 / .tm2 / .wdp / .webp

以前から使っている `mf.ini` に新しい拡張子は自動で追加されません。未登録の形式は G で開くか、`[extensions]` に追記してください。
変更はアプリの再起動で反映されます。

```ini
[extensions]
.png  ---- &graphicviewer;
.avif ---- &graphicviewer;
# 標準拡張子の割り当てを無効にする例:
.gif  ---- &none;
```

アーカイブの中の画像も開け、同じフォルダーの画像を続けてめくれます。

## 電子書籍とコミック

EPUB は本の読み順に従って、ページの中の画像を表示します。本文の文字は表示しません。CBZ・CBR・CB7 と、通常の ZIP・RAR・7z を G で開いた場合は、中の画像を名前の順に表示します。通常のアーカイブは、Enter ならファイル一覧で中を開きます。

前後の移動、Home、End、再読み込みは本の中で働きます。PDF・AI、パスワード付きのアーカイブ、保護された電子書籍は対象外です。エディタや Windows の関連付けで開くときは、本のファイルを渡します。

## 操作

| 操作 | キー | Fキーの命令 |
| :--- | :--- | :--- |
| 操作一覧の表示 | F1 | &help; |
| ウィンドウに合わせる ⇔ 等倍 | F2 / ダブルクリック | &fit; |
| ウィンドウに合わせる | 0 | |
| 等倍 | 1 | |
| 前の画像 | F3 / ← / ↑ / BackSpace / P | &previous; |
| 次の画像 | F4 / → / ↓ / Space / N | &next; |
| 最初・最後の画像 | Home / End | |
| 拡大・縮小 | F11 / Shift+F7、Shift+F6、PageUp・PageDown / + ・ - | &zoomin; / &zoomout; |
| 横幅に合わせる | F5 / W | &fitwidth; |
| 表示位置の移動 | Shift+矢印 / 左ドラッグ | |
| エディタで開く（画像のみ） | Shift+F5 | &editor; |
| 左右反転 | F6 / H | &flip; |
| 90度右に回転 | F7 / R | &rotate; |
| 背景の切替（黒 → 市松模様 → 白） | F8 / B | &background; |
| 再読み込み | F9 | &reload; |
| Windowsの関連付けで開く | F10 | &associated; |
| 閉じる | F12 / Enter / Esc | &close; |

- 画像・PDF のキーは、共通の `[keys.image]` で設定します。画面下部の表示名は通常が `%ifn01`〜`%ifn12`、Shift を押している間が `%isfn01`〜`%isfn12` です。`""` は空欄です。表示名を変えてもキーの割り当ては変わりません。
- `mf.ini` に書いたキーだけが有効です。
- 前後の画像は、同じフォルダーの対応形式のファイルを名前の順（1, 2, 10 の順）に並べてめくります。最後の次は最初に戻ります。
- 拡大・縮小は1回で1.25倍ずつ、5%〜3200%の範囲です。マウスホイールではカーソル位置、キーでは画面中央を基準にします。ウィンドウに合わせる表示では、小さい画像を等倍より大きくしません。
- 背景は次の画像に移っても保ちます。回転・反転・倍率は、次の画像に移ると元に戻ります。
- エディタは `%imageEditorPath` で指定したアプリを起動し、表示中の画像を渡します。空欄なら設定方法を表示します。環境変数を使え、相対パスは `mf.exe` のフォルダーが基準です。アーカイブの中の画像は取り出したコピーを渡すので、編集結果はアーカイブに反映されません。

```ini
[keys.image]
%imageEditorPath "C:\Tools\ImageEditor\editor.exe"
>KEY_F5  ---- &associated;
>KEY_F11 ---- &background;
>KEY_F5  -s-- &editor;
```

`%imageEditorPath` は、値なしか `""` にすると解除できます。

## PDFの操作

PDF も同じキーと画面下部の表示で操作します。前後の移動は文書の中のページが対象で、先頭・末尾で止まります。左右反転・拡大縮小・幅合わせ・回転ができ、元のファイルは書き換えません。エディタは画像だけで使えます。

ダブルクリックは画像と同じく、ウィンドウに合わせる表示と等倍を切り替えます。マウスホイールはページの移動かスクロール、Ctrl+ホイールは拡大・縮小です。

## 画面の表示

下部のステータスに、ファイル名・形式と縦横のピクセル数・ファイルサイズ・倍率（`[Fit: 50%]` または `[100%]`）を表示します。
右側にはフォルダー内の位置を `Img 3/10  [30%]` のように表示します。AI ファイルでは `Artboard 1/2` も表示します。

## Adobe Illustrator（.ai）

PDF互換で保存した `.ai` を表示します。Illustrator のインストールは不要です。通常のフォルダーとアーカイブの中の両方が対象です。
`mf.ini` に `.ai` の行がないときは、`G` で開くか、`[extensions]` に `.ai ---- &graphicviewer;` を追加してください。

- F3/F4・左右キーでアートボードを順に移動します。最後／最初からさらに進むと次／前の画像ファイルへ移動します。フォルダーに AI が1つだけなら、アートボードの中で循環します。
- F9 の再読み込みは先頭のアートボードに戻ります。
- アートボードの外のオブジェクトと、レイヤーの切り替えには対応していません。
- 古い形式や、PDF互換なしで保存した AI は表示できません。Illustrator の保存設定「PDF互換ファイルを作成」を有効にして保存し直してください。
- 背景は白で表示します。大きく拡大すると粗くなります。

参考: [Adobe公式・Illustrator AI形式での保存](https://helpx.adobe.com/illustrator/desktop/save-and-export/export-files-to-different-formats/save-artwork-in-illustrator-ai-format.html)
