using MailVault.Core.Domain;
using MailVault.Ingestion;

namespace MailVault.Tests.Text;

public class AddressParserTests
{
    [Fact]
    public void Addresses_are_taken_out_of_any_recipient_list()
    {
        Assert.Equal(["an.tran@acmefirm.com", "ke_toan+thue@abc.com.vn", "o'neil@delta.vn"],
            AddressParser.ExtractAddresses("\"Tran Van An\" <An.Tran@AcmeFirm.com>; ke_toan+thue@abc.com.vn, O'Neil@delta.vn; Phòng kế toán"));
        Assert.Empty(AddressParser.ExtractAddresses(null));
        Assert.Empty(AddressParser.ExtractAddresses("/O=ACME/OU=EXCHANGE/CN=RECIPIENTS/CN=AN"));
    }

    [Theory]
    [InlineData("CFO@Delta.VN", "delta.vn")]
    [InlineData("CFO <cfo@delta.vn>", "delta.vn")]
    [InlineData("\"a@b\"@delta.vn", "delta.vn")]
    [InlineData("không có địa chỉ", null)]
    [InlineData("  ", null)]
    public void Domain_of_an_address(string address, string? domain) => Assert.Equal(domain, AddressParser.Domain(address));

    [Theory]
    [InlineData("delta.vn", "delta.vn", true)]
    [InlineData("mail.delta.vn", "@Delta.vn", true)]
    [InlineData("mail.delta.vn", "*.delta.vn", true)]
    [InlineData("notdelta.vn", "delta.vn", false)]                 // only whole labels
    [InlineData("delta.vn", "mail.delta.vn", false)]
    [InlineData("delta.vn", "@", false)]                           // an empty rule matches nothing, not everything
    [InlineData(null, "delta.vn", false)]
    public void Domain_rules_cover_sub_domains(string? domain, string rule, bool match) => Assert.Equal(match, AddressParser.DomainMatches(domain, rule));

    [Fact]
    public void A_rule_is_an_address_or_a_domain()
    {
        Assert.True(AddressParser.ParticipantMatches("cfo@delta.vn", " CFO@delta.vn "));
        Assert.False(AddressParser.ParticipantMatches("ceo@delta.vn", "cfo@delta.vn"));
        Assert.True(AddressParser.ParticipantMatches("ceo@delta.vn", "@delta.vn"));
        Assert.False(AddressParser.ParticipantMatches("ceo@delta.vn", " "));
        Assert.True(AddressParser.IsAddressPattern("cfo@delta.vn"));
        Assert.False(AddressParser.IsAddressPattern("@delta.vn"));
        Assert.True(AddressParser.IsSmtp("cfo@delta.vn"));
        Assert.False(AddressParser.IsSmtp("/O=ACME/CN=AN"));
        Assert.False(AddressParser.IsSmtp(null));
    }
}

public class BodyTextTests
{
    [Theory]
    [InlineData(@"{\rtf1\ansi\ansicpg1258 \'d0\'f4ng}", "Đông")]                              // bytes follow the declared code page
    [InlineData(@"{\rtf1\uc1 H\u7907?p \u273?\u7891?ng}", "Hợp đồng")]                        // \uN, then the fallback character is skipped
    [InlineData(@"{\rtf1\uc2 \u7871\'3f\'3fA}", "ếA")]                                        // two fallback bytes
    [InlineData(@"{\rtf1\u-3?x}", "\uFFFDx")]                                                 // negative = above 32767
    [InlineData(@"{\rtf1{\fonttbl{\f0 Arial;}}{\*\generator Word;}{\info{\title Secret}}Text}", "Text")]
    [InlineData(@"{\rtf1 a\{b\}c\\d\~e\tab f\line g}", "a{b}c\\d e f\ng")]
    [InlineData(@"{\rtf1\ansicpg99999 ok}", "ok")]                                            // unknown code page: keep the default
    [InlineData(@"{\rtf1 cut\", "cut")]
    [InlineData("", "")]
    public void Rtf_to_text(string rtf, string text) => Assert.Equal(text, RtfText.ToText(rtf));

    [Theory]
    [InlineData("<p>A &amp; B</p><p>C</p>", "A & B\nC\n")]
    [InlineData("<ul><li>Một</li><li>Hai</li></ul>", "- Một\n- Hai\n")]
    [InlineData("<table><tr><td>Thuế</td><td>10%</td></tr></table>", " Thuế 10%\n")]
    [InlineData("<title>T</title><style>p{}</style><script>x()</script>Chỉ chữ", "Chỉ chữ")]
    [InlineData("a\r\nb<br>c", "a b\nc")]
    [InlineData("<div><div>lồng</div></div>nhau", "lồng\nnhau")]
    [InlineData(null, "")]
    public void Html_to_text(string? html, string text) => Assert.Equal(text, HtmlText.ToText(html));
}
