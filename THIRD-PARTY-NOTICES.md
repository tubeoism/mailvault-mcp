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

## NuGet packages

PstBuilder (MIT, PST writer — https://github.com/ml-ls/PST-Builder), MaterialDesignThemes / MaterialDesignInXamlToolkit (MIT),
MimeKit (MIT), AngleSharp (MIT), ClosedXML (MIT), DocumentFormat.OpenXml (MIT), PdfPig (Apache-2.0), Markdig (BSD-2-Clause), PDFsharp / MigraDoc 6.2 (MIT), Microsoft.ML.OnnxRuntime (MIT), Dapper (Apache-2.0), Microsoft.Data.Sqlite (MIT),
Microsoft.Extensions.* (MIT), ModelContextProtocol (MIT),
CommunityToolkit.Mvvm (MIT), H.NotifyIcon.Wpf (MIT), xUnit (Apache-2.0).
