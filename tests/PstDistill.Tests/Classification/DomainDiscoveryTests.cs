using PstDistill.Core.Classification;
using PstDistill.Core.Domain;
using PstDistill.Core.Ingestion;

namespace PstDistill.Tests.Classification;

public class AddressRuleTests
{
    private static ClassificationResult Classify(RuleSet rules, params string[] participants) =>
        new ThreadClassifier(rules).Classify(new ClassificationInput(participants, "OMEGA: Review of May", "", ["Inbox"]));

    [Fact]
    public void Gmail_address_rule_identifies_client_but_whole_gmail_domain_does_not()
    {
        var rules = new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            ClientDomains = [new() { Domain = "lan.omega@gmail.com", ClientName = "OMEGA" }],
        };
        Assert.Equal("OMEGA", Classify(rules, "a@acmefirm.com", "Lan.OMEGA@gmail.com").ClientName);
        Assert.Equal(ThreadGroup.Internal, Classify(rules, "a@acmefirm.com", "someone.else@gmail.com").Group);
    }

    [Fact]
    public void Address_rule_beats_domain_rule()
    {
        var rules = new RuleSet
        {
            ClientDomains =
            [
                new() { Domain = "auditco.vn", ClientName = "Auditco" },
                new() { Domain = "sigma.partner@auditco.vn", ClientName = "Sigma" },
            ],
        };
        Assert.Equal("Sigma", Classify(rules, "sigma.partner@auditco.vn").ClientName);
    }

    [Fact]
    public void Neutral_participants_do_not_block_project_group()
    {
        var rules = new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            Projects = [new() { ProjectName = "OMEGA", Pattern = "omega" }],
            Neutral = [new() { Pattern = "auditvn.vn" }, new() { Pattern = "office.scanner@gmail.com" }],
        };
        var r = Classify(rules, "a@acmefirm.com", "kiemtoan@auditvn.vn", "office.scanner@gmail.com");
        Assert.Equal(ThreadGroup.Project, r.Group);
        Assert.Equal(ThreadGroup.Internal, Classify(rules, "a@acmefirm.com", "x@other.vn").Group);
    }
}

public class DomainDiscoveryTests
{
    private static readonly DateTime T = new(2016, 5, 1, 2, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("delta: review of jul", "DELTA")]
    [InlineData("[omega] quý i.2016", "OMEGA")]
    [InlineData("theta - review tháng 8.2016", "THETA")]
    [InlineData("kappa/ oct 2016/ review noted", "KAPPA")]
    [InlineData("[sigma vietnam 2015] phát hành báo cáo", "SIGMA VIETNAM")]
    [InlineData("hello there", null)]
    [InlineData("2016 - kế hoạch", null)]
    public void Extracts_client_codes_from_subject_prefixes(string subject, string? expected) =>
        Assert.Equal(expected, DomainDiscovery.ExtractCode(subject));

    [Fact]
    public async Task Discovers_domains_splits_public_providers_and_reflects_tags()
    {
        using var ws = new TempWorkspace();
        var f = new FakeMailSourceFactory();
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "DELTA: Review of Jul", "ke.toan@delta.vn", "tu@acmefirm.com", T, "a"),
                Mail.Msg("2", "RE: DELTA: Review of Jul", "tu@acmefirm.com", "ke.toan@delta.vn", T.AddDays(1), "b"),
                Mail.Msg("3", "[OMEGA] Quý I", "ngan.omega@gmail.com", "tu@acmefirm.com", T, "c"),
                Mail.Msg("4", "[OMEGA] Quý II", "ngan.omega@gmail.com", "tu@acmefirm.com", T.AddDays(60), "d"),
                Mail.Msg("5", "Lunch", "friend@gmail.com", "tu@acmefirm.com", T, "e"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);

        var rules = new RuleSet { InternalDomains = [new() { Domain = "acmefirm.com" }] };
        var list = DomainDiscovery.Discover(ws.Repo, rules);
        var delta = list.Single(d => d.Key == "delta.vn");
        Assert.Equal(2, delta.Emails);
        Assert.Equal("DELTA", delta.SuggestedName);
        Assert.Contains(list, d => d.Key == "ngan.omega@gmail.com" && d.IsAddress && d.SuggestedName == "OMEGA");
        Assert.DoesNotContain(list, d => d.Key == "gmail.com");
        Assert.Equal(ParticipantTag.Internal, list.Single(d => d.Key == "acmefirm.com").CurrentTag);

        DomainDiscovery.ApplyTag(rules, "delta.vn", ParticipantTag.Client, "Delta");
        DomainDiscovery.ApplyTag(rules, "friend@gmail.com", ParticipantTag.Neutral, null);
        DomainDiscovery.ApplyTag(rules, "delta.vn", ParticipantTag.Client, "DELTA Vietnam");   // re-tag replaces
        Assert.Single(rules.ClientDomains);
        Assert.Equal("DELTA Vietnam", rules.ClientDomains[0].ClientName);
        Assert.Equal((ParticipantTag.Client, "DELTA Vietnam"), DomainDiscovery.CurrentTag("delta.vn", rules));
        Assert.Equal(ParticipantTag.Neutral, DomainDiscovery.CurrentTag("friend@gmail.com", rules).Tag);

        ws.Repo.SaveRules(rules);
        var reloaded = ws.Repo.LoadRules();
        Assert.Single(reloaded.Neutral);
    }
}
