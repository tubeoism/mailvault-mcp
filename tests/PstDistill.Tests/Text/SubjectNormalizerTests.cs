using PstDistill.Core.Text;

namespace PstDistill.Tests.Text;

public class SubjectNormalizerTests
{
    [Theory]
    [InlineData("RE: Báo cáo thuế", "báo cáo thuế")]
    [InlineData("Re: RE: FW: Quarterly VAT", "quarterly vat")]
    [InlineData("TL: Thủ tục thông báo", "thủ tục thông báo")]
    [InlineData("Trả lời: Hợp đồng dịch vụ", "hợp đồng dịch vụ")]
    [InlineData("Chuyển tiếp: Hồ sơ quyết toán", "hồ sơ quyết toán")]
    [InlineData("[EXTERNAL] RE:  Audit   plan 2024", "audit plan 2024")]
    [InlineData("AW: WG: Rechnung", "rechnung")]
    [InlineData("Re[2]: Invoice", "invoice")]
    [InlineData("Ref: Invoice 123", "ref: invoice 123")]
    public void Strips_reply_and_forward_prefixes(string input, string expected) =>
        Assert.Equal(expected, SubjectNormalizer.Normalize(input));

    [Fact]
    public void Composed_and_decomposed_Vietnamese_normalise_identically()
    {
        var composed = "Báo cáo thuế";
        var decomposed = composed.Normalize(System.Text.NormalizationForm.FormD);
        Assert.Equal(SubjectNormalizer.Normalize(composed), SubjectNormalizer.Normalize("RE: " + decomposed));
    }

    [Theory]
    [InlineData("RE: x", true)]
    [InlineData("TR: x", true)]
    [InlineData("Weekly report", false)]
    public void Detects_reply_or_forward(string s, bool expected) => Assert.Equal(expected, SubjectNormalizer.IsReplyOrForward(s));
}
