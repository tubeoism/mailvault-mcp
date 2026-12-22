using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Core.Search;
using MailVault.Tests.Analysis;

namespace MailVault.Tests.Search;

/// <summary>Search by sender / recipient without words, and several clients / projects at once (incl. "not labelled").</summary>
public class SearchFilterTests
{
    private static readonly DateTime T = new(2024, 5, 6, 3, 0, 0, DateTimeKind.Utc);

    private static async Task<TempWorkspace> SeedAsync()
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            ClientDomains = [new() { Domain = "delta.vn", ClientName = "Delta" }, new() { Domain = "abc.com.vn", ClientName = "ABC" }],
        });
        var path = Path.Combine(ws.Root, "2024.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Hợp đồng dịch vụ tư vấn thuế", "cfo@delta.vn", "an@acmefirm.com", T, "Gửi anh dự thảo hợp đồng.", "<h1@d>"),
                Mail.Msg("2", "RE: Hợp đồng dịch vụ tư vấn thuế", "an@acmefirm.com", "cfo@delta.vn", T.AddHours(3), "Đồng ý điều khoản.", "<h2@a>", "<h1@d>"),
                Mail.Msg("3", "Quyết toán thuế ABC", "ketoan@abc.com.vn", "an@acmefirm.com", T.AddDays(30), "Nhờ anh rà soát.", "<c1@b>"),
                Mail.Msg("4", "Lịch họp nội bộ", "an@acmefirm.com", "binh@acmefirm.com", T.AddDays(2), "Họp 9h thứ Hai.", "<n1@a>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        return ws;
    }

    [Fact]
    public async Task An_underscore_in_an_address_is_a_letter_not_a_wildcard()
    {
        using var ws = await SeedAsync();
        using (var c = ws.Repo.Db.Open())
        {
            Dapper.SqlMapper.Execute(c, "UPDATE emails SET sender_address='a_b@abc.com.vn' WHERE sender_address='ketoan@abc.com.vn'");
            Dapper.SqlMapper.Execute(c, "UPDATE emails SET sender_address='axb@delta.vn' WHERE sender_address='cfo@delta.vn'");
        }
        var svc = new SearchService(ws.Repo);
        Assert.Equal("Quyết toán thuế ABC", Assert.Single(svc.BrowseEmails(new SearchFilters(Sender: "a_b@")).Items).Subject);
        Assert.Equal(1, svc.SearchEmails("thuế", new SearchFilters(Sender: "a_b")).Total);
        var ops = new MailVault.Core.Agent.WorkspaceOperations(ws.Repo, ws.Workspace);
        Assert.Equal(1, ops.SearchEmails(sender: "a_b@").Total);
        Assert.Equal(1, ops.SearchEmails(sender: "@abc.com.vn").Total);
        Assert.Equal(1, ops.SearchThreads(domain: "abc.com.vn").Total);
    }

    [Fact]
    public async Task Every_page_knows_the_number_of_matches_even_past_the_end()
    {
        using var ws = await SeedAsync();
        var svc = new SearchService(ws.Repo);
        foreach (var offset in new[] { 0, 1, 99 })
        {
            var emails = svc.SearchEmails("thuế", limit: 1, offset: offset);
            Assert.Equal((3, offset > 9 ? 0 : 1), (emails.Total, emails.Items.Count));
            var threads = svc.SearchThreads("thuế", limit: 1, offset: offset);
            Assert.Equal((2, offset > 9 ? 0 : 1), (threads.Total, threads.Items.Count));
            var browse = svc.BrowseEmails(new SearchFilters(Recipient: "an@acmefirm.com"), limit: 1, offset: offset);
            Assert.Equal((2, offset > 9 ? 0 : 1), (browse.Total, browse.Items.Count));
        }
        Assert.Equal(0, svc.SearchEmails("khongcotunay").Total);
        var newest = svc.SearchEmails("thuế", sort: SearchSort.Newest).Items.Select(i => i.EmailId).ToList();
        Assert.Equal(newest.AsEnumerable().Reverse(), svc.SearchEmails("thuế", sort: SearchSort.Oldest).Items.Select(i => i.EmailId));
    }

    [Fact]
    public async Task Emails_are_listed_by_sender_or_recipient_without_words()
    {
        using var ws = await SeedAsync();
        var svc = new SearchService(ws.Repo);
        Assert.False(new SearchFilters().Narrows);
        Assert.True(new SearchFilters(Recipient: "x").Narrows);

        var fromDelta = svc.BrowseEmails(new SearchFilters(Sender: "@delta.vn"));
        Assert.Equal(["Hợp đồng dịch vụ tư vấn thuế"], fromDelta.Items.Select(i => i.Subject));

        var toCfo = svc.BrowseEmails(new SearchFilters(Recipient: "cfo@delta"));
        Assert.Equal(["RE: Hợp đồng dịch vụ tư vấn thuế"], toCfo.Items.Select(i => i.Subject));

        var toAn = svc.BrowseEmails(new SearchFilters(Recipient: "an@acmefirm.com"), SearchSort.Oldest);
        Assert.Equal(2, toAn.Total);
        Assert.Equal("Hợp đồng dịch vụ tư vấn thuế", toAn.Items[0].Subject);           // oldest first

        // With words the recipient narrows the full-text hits too.
        var hits = svc.SearchEmails("hop dong", new SearchFilters(Recipient: "cfo@delta.vn"));
        Assert.Equal(["RE: Hợp đồng dịch vụ tư vấn thuế"], hits.Items.Select(i => i.Subject));
    }

    [Fact]
    public async Task Several_clients_and_the_unlabelled_ones_can_be_picked_together()
    {
        using var ws = await SeedAsync();
        var svc = new SearchService(ws.Repo);

        var labels = ws.Repo.ListThreadLabels();
        Assert.Contains(labels.Clients, l => l.Name == "Delta" && l.Threads == 1);
        Assert.Contains(labels.Clients, l => l.Name == "" && l.Threads == 1);            // the internal thread has no client

        Assert.Equal(2, svc.BrowseThreads(new SearchFilters(Clients: ["Delta", "ABC"])).Total);
        var unlabelled = svc.BrowseThreads(new SearchFilters(ClientUnlabeled: true));
        Assert.Equal(["Lịch họp nội bộ"], unlabelled.Items.Select(i => i.Subject));
        Assert.Equal(2, svc.BrowseThreads(new SearchFilters(Clients: ["ABC"], ClientUnlabeled: true)).Total);

        // Thread search with a sender filter only returns threads that have an email from that sender.
        var threads = svc.SearchThreads("thue", new SearchFilters(Sender: "ketoan@abc"));
        Assert.Equal(["Quyết toán thuế ABC"], threads.Items.Select(i => i.Subject));

        // The review list filters the same way.
        Assert.Single(ws.Repo.QueryThreads(new ThreadQuery(Clients: ["Delta"])));
        Assert.Equal(2, ws.Repo.QueryThreads(new ThreadQuery(Clients: ["Delta"], ClientUnlabeled: true)).Count);
        Assert.Single(ws.Repo.QueryThreads(new ThreadQuery(Group: ThreadGroup.Internal)));
    }
}
