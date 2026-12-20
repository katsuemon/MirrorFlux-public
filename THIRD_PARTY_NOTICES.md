# MirrorFlux third-party notices

MirrorFlux original work is GPL-3.0-or-later. See LICENSE (LICENSE.txt in the
portable ZIP) and COPYRIGHT.txt.
Third-party components retain their own licenses and copyright notices; this
file does not relicense them. License texts and notices are in the licenses/
folder. Paths under Assets/, native/ and third_party/ refer to the source code.

## Components

| Component | Terms / evidence |
| --- | --- |
| Iris ImageLoading / LayerRendering | Same author as MirrorFlux; GPL-3.0-or-later as part of MirrorFlux; third_party/Iris/README.md lists the copied commit |
| TIFF LogLuv chromaticity table | Greg Ward Larson and Silicon Graphics, Inc.; copyright, permission, advertising restriction and disclaimer in licenses/upstream/Iris/LogLuvChromaticity-NOTICE.txt |
| VP8 normative constants (RFC 6386) | RFC copyright and WebM notices in licenses/upstream/Iris/VP8-RFC6386.txt |
| SAI / SAI2 / CLIP layer readers | Ported from GrazySAI (MIT, grazyping) and clipfile-rs (MIT, Aodaruma); licenses/upstream/Iris/GrazySAI-LICENSE.txt and clipfile-rs-LICENSE.txt |
| Microsoft.Data.Sqlite 11.0.1 | MIT; licenses/nuget |
| SQLitePCLRaw 3.0.5 | Apache-2.0; licenses/nuget |
| SQLite 3.53.4 (e_sqlite3.dll) | Public domain; licenses/nuget/SQLite-3.53.4/LICENSE.txt |
| X11 color names used for XPM | X.Org rgb distribution notice in licenses/upstream/Iris/X11-rgb-COPYING.txt |
| Game_Music_Emu 0.6.5 / Nuked OPN2 | LGPL-2.1-or-later; Assets/Gme and native/gme |
| GME emu2413 | MIT, Mitsutaka Okazaki; Assets/Gme/emu2413-LICENSE.txt |
| GME zlib | Zlib; Assets/Gme/zlib-LICENSE.txt and source.zip |
| Independent chip host | GPL-2.0-or-later cores combined with BSD/MIT/zlib/LGPL components; Assets/Chips/provenance.json and notices |
| ymfm | BSD-3-Clause, Aaron Giles; Assets/Ymfm |
| LhASsA | BSD-2-Clause; Assets/Lha |
| MultiPCM display | BSD; Assets/MultiPCM/LICENSE.txt |
| AvalonEdit | MIT; Assets/AvalonEdit and licenses/upstream/AvalonEdit |
| Hst.Compression / Hst.Core | MIT; licenses/nuget and licenses/upstream/hst-core |
| NAudio | MIT; licenses/upstream/NAudio |
| Markdig | BSD-2-Clause; licenses/upstream/markdig |
| SharpCompress 0.50.7 modified | MIT and per-file notices; all RAR implementation removed; third_party/SharpCompress/MODIFICATIONS.json |
| libarchive 3.8.11 (RAR5) | BSD-2-Clause, per-file BSD-3-Clause/public domain; BLAKE2 CC0 option; Assets/Rar |
| unarr 1.2.0 (RAR2/3/4) | LGPL-3.0 with public-domain exceptions; Assets/Rar |
| XADMaster RAR1.5 C adaptation | LGPL-2.1-or-later, MacPaw Way Ltd.; native/rar/xadmaster and rar15.c |
| .NET / WindowsDesktop and Microsoft packages | Package-specific notices in licenses/dotnet and licenses/nuget |
| LLVM-MinGW compiler runtime | LLVM exceptions / MinGW notices in each native asset group |

## Corresponding source

The matching source distribution includes the application and Iris libraries
in the source tree and the managed upstream archives in the Sources companion.
GME, RAR, ymfm, LHA and independent chip DLLs can be rebuilt from their source.zip and replaced the same way. Modification, relinking and reverse
engineering to debug library modifications are permitted. There are no signing
keys or installation keys required by MirrorFlux. Preserve all notices when
redistributing modified versions.

Unused System.Data.SqlClient and proprietary native SNI are excluded from
runtime assets. A package appearing in the restore graph is not proof that its
binary is distributed; licenses/nuget-runtime.json records that distinction.

No game ROM, recorded waveform or user music is licensed or distributed by
MirrorFlux. See EXTERNAL-DATA.txt (docs/external-data.txt in the source). The original application icon was made
by katsuemon, as confirmed on 2026-11-11; it is covered by the application license.

## Image codec distribution profile

Iris decodes PSD/PSB, CLIP STUDIO PAINT (stored canvas image), PaintTool SAI/SAI2, DDS, EXR, GIF, WebP, MAG, MKI, Pi, Q4, PIC2, X68000 PIC, PlayStation TIM/TIM2, supported JPEG 2000 streams and uncompressed/JPEG 2000 HEIF, and is the fallback for other raster formats Windows cannot read.
The EPUB reading order code is adapted from Iris by the same author.
HEVC and AV1 decoding use installed Windows codecs. No AVC/H.264, HEVC or AV1
decoder is included. FreeImage, Magick.NET, libheif, libde265, SkiaSharp and SVG.NET are
not included.
