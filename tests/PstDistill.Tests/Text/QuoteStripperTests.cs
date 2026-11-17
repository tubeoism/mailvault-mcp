using PstDistill.Core.Text;

namespace PstDistill.Tests.Text;

public class QuoteStripperTests
{
    private static string L(params string[] lines) => string.Join("\n", lines);

    [Fact]
    public void English_gmail_reply_is_cut_at_on_wrote_and_signature_removed()
    {
        var body = L("Hi John,", "", "The revised budget is approved at USD 12,000.", "", "Best regards,", "Anna",
            "Senior Manager | Acme Consulting", "", "On Mon, 3 Jun 2024 at 10:15, John Smith <john@client.com> wrote:",
            "> Please approve the revised budget.", "> Thanks");
        var r = QuoteStripper.Strip(body);
        Assert.Equal("Hi John,\n\nThe revised budget is approved at USD 12,000.", r.Delta);
        Assert.True(r.HadQuote);
        Assert.True(r.HadSignature);
        Assert.Contains("Please approve", r.QuotedTail);
    }

    [Fact]
    public void Wrapped_on_wrote_line_is_detected()
    {
        var body = L("Confirmed.", "", "On Tue, Jun 4, 2024 at 9:00 AM Nguyen Van A <a@x.vn>", "wrote:", "> old");
        Assert.Equal("Confirmed.", QuoteStripper.Strip(body).Delta);
    }

    [Fact]
    public void Vietnamese_vao_da_viet_reply_is_cut()
    {
        var body = L("Chào anh,", "Em gửi lại tờ khai đã chỉnh sửa.", "",
            "Vào Th 2, 3 thg 6, 2024 lúc 10:15 Nguyễn Văn A <a@khachhang.vn> đã viết:", "> Nhờ em sửa tờ khai");
        Assert.Equal("Chào anh,\nEm gửi lại tờ khai đã chỉnh sửa.", QuoteStripper.Strip(body).Delta);
    }

    [Fact]
    public void Outlook_english_header_block_is_cut()
    {
        var body = L("Dear All", "", "Please find attached the final report.", "",
            "From: Tran Thi B <b@acmefirm.com>", "Sent: Monday, June 3, 2024 10:15 AM", "To: Le Van C <c@acmefirm.com>",
            "Subject: RE: Final report", "", "Draft attached.");
        Assert.Equal("Dear All\n\nPlease find attached the final report.", QuoteStripper.Strip(body).Delta);
    }

    [Fact]
    public void Outlook_vietnamese_header_block_is_cut()
    {
        var body = L("Như vậy chốt lại là chúng ta sẽ lập cả 2 form này.", "", "Trân trọng,", "Hải", "",
            "Từ: Nguyễn Văn D <d@acmefirm.com>", "Đã gửi: Thứ Hai, 3 tháng 6, 2024 10:15", "Đến: Vietnam <vietnam@acmefirm.com>",
            "Chủ đề: Thủ tục thông báo thay đổi thông tin đăng ký thuế", "", "Nội dung cũ");
        Assert.Equal("Như vậy chốt lại là chúng ta sẽ lập cả 2 form này.", QuoteStripper.Strip(body).Delta);
    }

    [Fact]
    public void Original_message_separator_is_cut()
    {
        var body = L("Noted, thanks.", "", "-----Original Message-----", "From: x@y.com", "Sent: today", "To: z@y.com", "Subject: hi", "", "old");
        Assert.Equal("Noted, thanks.", QuoteStripper.Strip(body).Delta);
    }

    [Fact]
    public void Underscore_separator_followed_by_header_is_cut()
    {
        var body = L("OK.", "________________________________", "From: A <a@b.com>", "Sent: Monday", "To: C <c@d.com>", "Subject: X", "", "old");
        Assert.Equal("OK.", QuoteStripper.Strip(body).Delta);
    }

    [Fact]
    public void Plain_dashes_without_header_are_kept() =>
        Assert.Equal("Item A\n-----\nItem B", QuoteStripper.Strip(L("Item A", "-----", "Item B")).Delta);

    [Fact]
    public void A_from_line_inside_content_is_not_a_quote() =>
        Assert.Equal("From: the tax office we received the notice.\nPlease review.",
            QuoteStripper.Strip(L("From: the tax office we received the notice.", "Please review.")).Delta);

    [Fact]
    public void Sole_thanks_message_is_not_emptied() => Assert.Equal("Thanks", QuoteStripper.Strip("Thanks").Delta);

    [Fact]
    public void Mobile_footer_and_disclaimer_are_removed()
    {
        Assert.Equal("Approved.", QuoteStripper.Strip(L("Approved.", "", "Sent from my iPhone")).Delta);
        Assert.Equal("Please file by 30 June.",
            QuoteStripper.Strip(L("Please file by 30 June.", "", "CONFIDENTIALITY NOTICE: This email and any attachments are confidential.")).Delta);
    }

    [Fact]
    public void Gt_quoted_lines_are_dropped() =>
        Assert.Equal("Yes, agreed.", QuoteStripper.Strip(L("Yes, agreed.", "> earlier text", "> more")).Delta);
}
