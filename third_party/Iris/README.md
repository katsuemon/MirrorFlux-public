# Iris の画像読み込み部

Iris の main（5aeca58、2026-12-19）の src/ImageLoading と src/LayerRendering を基にした。AVIF は Windows の拡張機能で読む。HEVC の復号コードは含めず、HEVC 圧縮の HEIC/HEIF は Windows のコーデックだけで読む。非圧縮・JPEG 2000 の HEIF は内蔵の処理も使える。HEIF の分割画像（AVIF のタイルを Windows で1枚ずつ復号する処理を含む）は Iris と同じで、HevcDecoder などの HEVC の9ファイルと HeifProfile.Pixels.cs からの呼び出しだけを除き、切り出し範囲の検査は桁あふれしない式にしてある。XPM 色名表と Release 用のプロジェクト設定は MirrorFlux 独自のもの。外部 NuGet 参照は CLIP の読み込みに使う Microsoft.Data.Sqlite（SQLitePCLRaw と SQLite の DLL を含む）だけ。

73a42e6 の src/Iris/EpubBook.cs を Services/EpubBook.cs に移し、XML の読み込み量と正規表現の実行時間を制限した。読み順を取得できない場合は Services/ImageBook.cs が名前順に並べる。書庫は MirrorFlux の既存のライブラリで読む。画像ビューアとアルバム画像は Services/ImageFileDecoder.cs、スキャン PDF の JPX は ImageDecoder.DecodeJpeg2000 を使う。

CLIP は保存済みのキャンバス画像を表示し、SAI・SAI2 はレイヤーを合成して表示する。この3形式のレイヤーの読み込みは GrazySAI と clipfile-rs（どちらも MIT）を移植したもので、通知は `licenses/upstream/Iris/` に置く。ソフト名を読む ImageFileInfo.Software.cs と動画情報の Mp4Info.cs は Iris と同じものを含むが、MirrorFlux の画面では使っていない。

CMYK の PSD は、埋め込みの ICC で sRGB に変換する（CmykColor.cs）。ICC がなければ、PC に Adobe の JapanColor2001Coated.icc が入っていればそれを読み、なければ Windows の既定の変換を使う。ICC ファイルは同梱しない。

MAG・MKI・Pi・Q4・PIC2・TIM・TIM2 などの形式は、RECOIL（Q4・MKI ほか）と XV の xvpic2.c（PIC2）で形式を調べ、コードは写さずに書き起こした。`ImageDecoder.SquarePixelPic` は既定の true のまま使い、X68000 の PIC を引き伸ばさない。

同一作者の独自部分は従来どおりMirrorFluxの一部としてGPL-3.0-or-laterで配布する。TIFF LogLuv色度表は著作権・許諾・免責を原文どおり保持する。VP8定数表の出典はRFC 6386の11、13、14節。XPM色名表にはX11色名との対応がある。配布用の通知は `licenses/upstream/Iris/`。

PSD描画モードの7個の変換表は、作者がPSDの描画モードの結果を比較・計測して作った独自のデータで、MirrorFluxの一部としてGPL-3.0-or-laterで配布する。XPM色名表 `ImageLoading/XpmColors.txt` は、X.Org rgb 1.1.1（x.org の `rgb-1.1.1.tar.xz`、SHA-256 c80ff280a02f56c30fadc2dfa210fc6979c4ab968afa315278cb97768b64ecab）の `rgb.txt` から作り直した（2026-12-11）。名前は小文字にして空白を詰め、値の昇順に並べる。676個の名前がすべて X.Org の値と一致する。取り込み元の Iris の表は gray/grey の段階101個が1小さく、forestgreen と maroon が別の値の行に入っていたので、Iris から取り込み直すときもこの表を使う。
