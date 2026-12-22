# Third-party notices

## XstReader (Ms-PL)

`src/MailVault.Ingestion/Vendor/XstReader/` contains source code from **XstReader** by Dijji
(https://github.com/Dijji/XstReader, commit `3b7856c8`), licensed under the Microsoft Public License (Ms-PL).
The full license text is in `src/MailVault.Ingestion/Vendor/XstReader/LICENSE-MsPL.md`.

Modifications made for Mail Vault MCP, formerly Mail Vault CLI (each marked with a `(Mail Vault CLI)` comment):

- Files compiled for .NET 10 with `#nullable disable`; removed the WPF-only `using System.Windows;`.
- `NDB.GetReadStream`: explicit `FileAccess.Read` with `FileShare.ReadWrite | FileShare.Delete` (read-only access that
  tolerates Outlook holding the file open).
- `Map.ReadType`, `NDB.ReadAndDecompress`, `RtfDecompressor.Decompress`: exact reads (`ReadExactly`) — the original
  code ignored partial reads, which `DeflateStream` can return; fixed an off-by-one buffer size in `RtfDecompressor`.
- `Message`: added `MessageClass` and `NodeId`; `XstFile` reads `PidTagMessageClass` from the contents table.
- Removed every API that writes files (`XstFile.SaveAttachment(string …)`, `SaveAttachmentToFolder`, `SaveAttachmentsToFolder`,
  `SaveVisibleAttachmentsToAssociatedFolder`, `ExportMessageProperties` with its CSV helpers, `Message.ExportToFile`): the reader can only read source files.

## multilingual-e5-small (MIT)

The installer ships the embedding model used for search by meaning, unmodified: `onnx/model_quantized.onnx` and
`tokenizer.json` from https://huggingface.co/Xenova/multilingual-e5-small (revision `761b726d`), an ONNX export of
https://huggingface.co/intfloat/multilingual-e5-small by Liang Wang et al., MIT License. Installed under
`models\multilingual-e5-small`; downloaded at build time by `installer\Get-Model.ps1` (SHA-256 pinned).

## NuGet packages

PstBuilder (MIT, PST writer — https://github.com/ml-ls/PST-Builder), MaterialDesignThemes / MaterialDesignInXamlToolkit (MIT),
MaterialDesignColors (MIT), Microsoft.Xaml.Behaviors.Wpf (MIT), MimeKit (MIT), BouncyCastle.Cryptography (MIT, used by MimeKit), AngleSharp (MIT),
ClosedXML and ClosedXML.Parser (MIT) with ExcelNumberFormat (MIT), RBush.Signed (MIT) and SixLabors.Fonts 1.x (Apache-2.0), DocumentFormat.OpenXml (MIT), PdfPig (Apache-2.0), Markdig (BSD-2-Clause), PDFsharp / MigraDoc 6.2 (MIT), Microsoft.ML.OnnxRuntime (MIT), Dapper (Apache-2.0), Microsoft.Data.Sqlite (MIT), SQLitePCLRaw with SQLite (Apache-2.0; SQLite itself is public domain),
Microsoft.Extensions.* (MIT), ModelContextProtocol (Apache-2.0), Velopack (MIT, install and self-update — https://github.com/velopack/velopack),
CommunityToolkit.Mvvm (MIT), xUnit (Apache-2.0).
