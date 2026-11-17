using PstDistill.Core.Text;
using PstDistill.Core.Threading;

namespace PstDistill.Tests.Threading;

public class ThreadBuilderTests
{
    private static readonly DateTime T0 = new(2024, 6, 1, 8, 0, 0, DateTimeKind.Utc);

    private static ThreadInput Msg(long id, string subject, int dayOffset, string? msgId = null, string? irt = null,
        string? refs = null, string? conv = null, params string[] participants) => new()
    {
        Id = id, Subject = subject, NormalizedSubject = SubjectNormalizer.Normalize(subject), SentUtc = T0.AddDays(dayOffset),
        MessageId = msgId, InReplyTo = irt, References = refs, ConversationRoot = conv,
        Participants = participants.Length == 0 ? ["a@firm.com", "b@client.com"] : participants,
    };

    [Fact]
    public void Header_chain_links_replies()
    {
        var map = ThreadBuilder.Build([
            Msg(1, "Hợp đồng", 0, "<m1@x>"),
            Msg(2, "RE: Hợp đồng", 1, "<m2@x>", "<m1@x>", "<m1@x>"),
            Msg(3, "RE: Hợp đồng", 2, "<m3@x>", "<m2@x>", "<m1@x> <m2@x>"),
            Msg(4, "Other", 0, "<m4@x>"),
        ]);
        Assert.Equal(1, map[2]);
        Assert.Equal(1, map[3]);
        Assert.Equal(4, map[4]);
    }

    [Fact]
    public void Replies_sharing_a_missing_ancestor_are_joined()
    {
        // The original (m0) is not in the archive, but both replies reference it.
        var map = ThreadBuilder.Build([
            Msg(10, "RE: Audit", 1, "<a@x>", "<m0@x>", "<m0@x>"),
            Msg(11, "RE: Audit", 2, "<b@x>", "<m0@x>", "<m0@x>"),
        ]);
        Assert.Equal(map[10], map[11]);
    }

    [Fact]
    public void Outlook_conversation_index_links_messages_without_headers()
    {
        var map = ThreadBuilder.Build([
            Msg(1, "Kế hoạch kiểm toán", 0, conv: "abc"),
            Msg(2, "Kế hoạch kiểm toán - cập nhật", 3, conv: "abc"),
        ]);
        Assert.Equal(map[1], map[2]);
    }

    [Fact]
    public void Subject_fallback_requires_reply_prefix_and_participant_overlap()
    {
        var map = ThreadBuilder.Build([
            Msg(1, "Tờ khai thuế GTGT tháng 5", 0, participants: ["a@firm.com", "b@client.com"]),
            Msg(2, "TL: Tờ khai thuế GTGT tháng 5", 1, participants: ["b@client.com", "a@firm.com"]),
            Msg(3, "RE: Tờ khai thuế GTGT tháng 5", 2, participants: ["z@other.com"]),      // no overlap
        ]);
        Assert.Equal(1, map[2]);
        Assert.Equal(3, map[3]);
    }

    [Fact]
    public void Recurring_newsletters_without_reply_prefix_stay_separate()
    {
        var map = ThreadBuilder.Build([
            Msg(1, "Weekly tax bulletin", 0),
            Msg(2, "Weekly tax bulletin", 7),
        ]);
        Assert.NotEqual(map[1], map[2]);
    }

    [Fact]
    public void Subject_fallback_respects_time_window()
    {
        var map = ThreadBuilder.Build([
            Msg(1, "Quyết toán thuế TNDN", 0),
            Msg(2, "RE: Quyết toán thuế TNDN", 400),
        ]);
        Assert.NotEqual(map[1], map[2]);
    }

    [Fact]
    public void Thread_key_is_deterministic_minimum_id()
    {
        var items = new[]
        {
            Msg(7, "RE: X project", 1, "<b@x>", "<a@x>"),
            Msg(5, "X project", 0, "<a@x>"),
        };
        var m1 = ThreadBuilder.Build(items);
        var m2 = ThreadBuilder.Build(items.Reverse().ToList());
        Assert.Equal(5, m1[7]);
        Assert.Equal(m1, m2);
    }

    [Fact]
    public void ParseIds_handles_folded_headers_and_bare_ids()
    {
        Assert.Equal(["a@x", "b@y"], ThreadBuilder.ParseIds("<A@x>\r\n <b@y> <a@x>"));
        Assert.Equal(["bare@id"], ThreadBuilder.ParseIds("bare@id"));
        Assert.Empty(ThreadBuilder.ParseIds(null));
    }

    [Fact]
    public void ConversationRoot_uses_first_22_bytes()
    {
        var idx = Enumerable.Range(0, 27).Select(i => (byte)i).ToArray();
        var reply = idx.Concat(new byte[5]).ToArray();
        Assert.Equal(ThreadBuilder.ConversationRoot(idx), ThreadBuilder.ConversationRoot(reply));
        Assert.Null(ThreadBuilder.ConversationRoot(new byte[10]));
    }
}
