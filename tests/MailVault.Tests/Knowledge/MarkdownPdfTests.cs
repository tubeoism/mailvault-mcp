using MailVault.Core.Knowledge;

namespace MailVault.Tests.Knowledge;

public class MarkdownPdfTests
{
    [Fact]
    public void A_profile_becomes_a_readable_pdf()
    {
        const string Markdown = """
            # Hồ sơ khách hàng Delta

            Đã ký **hợp đồng** *dịch vụ* [E12/T3] &amp; phụ lục.

            1. Quyết toán thuế
               - Hoàn thuế
            2. Kiểm toán

            > Lập trường đã dùng

            | Mốc | Ngày | Ghi chú |
            |---|---|---|
            | Ký hợp đồng | 2024-05-06 |
            | Nghiệm thu | 2024-12-31 | Đủ chữ ký |

            ```
            mã = 1
            ```

            ---
            """;
        var file = Path.Combine(Path.GetTempPath(), $"mv-{Guid.NewGuid():N}.pdf");
        try
        {
            MarkdownPdf.Write(Markdown, file, "Hồ sơ Delta");
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(File.ReadAllBytes(file));
            Assert.Equal("Hồ sơ Delta", pdf.Information.Title);
            // Letters only: how spaces are written depends on the layout.
            var text = string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)).Replace(" ", "").Normalize();
            foreach (var part in new[] { "Hồ sơ khách hàng Delta", "hợp đồng dịch vụ [E12/T3] & phụ lục.", "1. Quyết toán thuế", "• Hoàn thuế", "2. Kiểm toán",
                                         "Lập trường đã dùng", "Ký hợp đồng", "2024-12-31", "Đủ chữ ký", "mã = 1" })
                Assert.Contains(part.Replace(" ", "").Normalize(), text);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void An_empty_profile_is_still_a_valid_pdf()
    {
        var file = Path.Combine(Path.GetTempPath(), $"mv-{Guid.NewGuid():N}.pdf");
        try
        {
            MarkdownPdf.Write("", file);
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(File.ReadAllBytes(file));
            Assert.Equal(1, pdf.NumberOfPages);
        }
        finally { File.Delete(file); }
    }
}
