using System.Text;
using PstDistill.Core.Text;

namespace PstDistill.Tests.Text;

public class ContentHasherTests
{
    private static readonly DateTimeOffset Sent = new(2024, 6, 3, 10, 15, 30, TimeSpan.FromHours(7));

    [Fact]
    public void Same_message_from_overlapping_backups_hashes_identically()
    {
        var a = ContentHasher.Compute("A@x.com", Sent, "RE: Báo cáo", "Nội dung\r\n  dòng 2 ");
        var b = ContentHasher.Compute("a@x.com", Sent.ToUniversalTime().AddMilliseconds(400), "Báo cáo", "Nội dung\ndòng 2");
        Assert.Equal(a, b);
    }

    [Fact]
    public void Nfd_and_nfc_bodies_hash_identically()
    {
        var body = "Kính gửi Quý Khách hàng";
        Assert.Equal(ContentHasher.Compute("a@x", Sent, "s", body),
                     ContentHasher.Compute("a@x", Sent, "s", body.Normalize(NormalizationForm.FormD)));
    }

    [Fact]
    public void Different_body_or_date_changes_hash()
    {
        var a = ContentHasher.Compute("a@x", Sent, "s", "body");
        Assert.NotEqual(a, ContentHasher.Compute("a@x", Sent, "s", "body 2"));
        Assert.NotEqual(a, ContentHasher.Compute("a@x", Sent.AddMinutes(1), "s", "body"));
        Assert.Equal(64, a.Length);
    }
}

public class TextNormalizerTests
{
    [Fact]
    public void Windows1258_bytes_decode_to_composed_vietnamese()
    {
        // Windows-1258 stores ê/â/ơ… precomposed but tone marks as combining characters:
        // "Trân trọng, kế" = T r 0xE2 n ␠ t r o 0xF2(dot below) n g , ␠ k 0xEA 0xEC(acute)
        byte[] bytes = [0x54, 0x72, 0xE2, 0x6E, 0x20, 0x74, 0x72, 0x6F, 0xF2, 0x6E, 0x67, 0x2C, 0x20, 0x6B, 0xEA, 0xEC];
        var decoded = TextNormalizer.Decode(bytes, 1258);
        Assert.Equal("Trân trọng, kế".Normalize(NormalizationForm.FormC), decoded);
        Assert.True(decoded.IsNormalized(NormalizationForm.FormC));
    }

    [Fact]
    public void Charset_takes_precedence_and_utf8_is_default()
    {
        var bytes = Encoding.UTF8.GetBytes("Thuế GTGT");
        Assert.Equal("Thuế GTGT", TextNormalizer.Decode(bytes, null, "utf-8"));
        Assert.Equal("Thuế GTGT", TextNormalizer.Decode(bytes));
    }

    [Fact]
    public void Stray_html_entities_are_decoded_only_when_present_in_bulk()
    {
        Assert.Equal("Kính gửi Quý Khách hàng",
            TextNormalizer.DecodeStrayEntities("K&iacute;nh g&#7917;i Qu&yacute; Kh&aacute;ch h&agrave;ng"));
        Assert.Equal("R&D budget &amp; plan", TextNormalizer.DecodeStrayEntities("R&D budget &amp; plan"));
    }

    [Fact]
    public void CleanBody_collapses_whitespace_but_keeps_paragraphs() =>
        Assert.Equal("a b\n\nc", TextNormalizer.CleanBody("a \t b\r\n\r\n\r\n\r\n  c  "));
}
