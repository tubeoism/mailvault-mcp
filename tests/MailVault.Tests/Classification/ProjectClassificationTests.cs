using Dapper;
using MailVault.Core.Classification;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;

namespace MailVault.Tests.Classification;

/// <summary>Recurring client engagements vs one-off engagements (M&amp;A, due diligence) with their own parties and period.</summary>
public class ProjectClassificationTests
{
    private static readonly DateTime Mar2024 = new(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    private static RuleSet Rules() => new()
    {
        InternalDomains = [new() { Domain = "acmefirm.com" }],
        ClientDomains = [new() { Domain = "abc.com.vn", ClientName = "ABC" }, new() { Domain = "sigma.vn", ClientName = "Sigma" }],
        Projects =
        [
            new() { ProjectName = "Quyết toán thuế 2023", Pattern = "quyết toán", ClientName = "ABC", Kind = ProjectKind.Recurring },
            new()
            {
                ProjectName = "DD - Project Phoenix", Pattern = "Phoenix", ClientName = "Omega", Kind = ProjectKind.OneOff,
                StartUtc = Mar2024, EndUtc = Mar2024.AddMonths(6),
                Parties =
                [
                    new() { Pattern = "omega.com.vn", Role = PartyRoles.Client, Name = "Omega" },
                    new() { Pattern = "delta.vn", Role = PartyRoles.Target, Name = "Delta" },
                ],
            },
        ],
    };

    private static ClassificationResult Classify(string[] who, string subject, DateTime when) =>
        new ThreadClassifier(Rules()).Classify(new ClassificationInput(who, subject, "", ["Inbox"], when, when));

    [Fact]
    public void Recurring_client_work_gets_a_project_subfolder_or_the_general_folder()
    {
        var r = Classify(["an@acmefirm.com", "ketoan@abc.com.vn"], "Hồ sơ quyết toán thuế TNDN", Mar2024);
        Assert.Equal((ThreadGroup.Client, "ABC", "Quyết toán thuế 2023", ProjectKind.Recurring), (r.Group, r.ClientName, r.ProjectName, r.ProjectKind));
        Assert.Equal(["ABC", "Quyết toán thuế 2023"], new ThreadRecord { Group = r.Group, ClientName = r.ClientName, ProjectName = r.ProjectName }.EntityFolders);

        var general = Classify(["an@acmefirm.com", "ketoan@abc.com.vn"], "Lịch họp tháng 4", Mar2024);
        Assert.Null(general.ProjectName);
        Assert.Equal(["ABC", ThreadRecord.GeneralFolder], new ThreadRecord { Group = general.Group, ClientName = "ABC" }.EntityFolders);
    }

    [Fact]
    public void A_party_of_a_one_off_engagement_files_the_thread_under_the_project_during_its_period()
    {
        var r = Classify(["an@acmefirm.com", "cfo@delta.vn"], "Danh mục tài liệu", Mar2024.AddMonths(2));
        Assert.Equal((ThreadGroup.Project, "DD - Project Phoenix", "Omega", ProjectKind.OneOff), (r.Group, r.ProjectName, r.ClientName, r.ProjectKind));
        var t = new ThreadRecord { Group = r.Group, ProjectName = r.ProjectName, ClientName = r.ClientName, ProjectKind = r.ProjectKind };
        Assert.Equal(["DD - Project Phoenix (KH: Omega)"], t.EntityFolders);

        // The same party a year later is not part of the engagement.
        Assert.Equal(ThreadGroup.Internal, Classify(["an@acmefirm.com", "cfo@delta.vn"], "Chào hỏi", Mar2024.AddYears(1)).Group);
    }

    [Fact]
    public void A_one_off_engagement_wins_over_a_regular_client_taking_part()
    {
        // Sigma is a regular client, but this thread is about Project Phoenix.
        var r = Classify(["an@acmefirm.com", "ceo@sigma.vn"], "Project Phoenix — kế hoạch DD", Mar2024.AddDays(10));
        Assert.Equal(ThreadGroup.Project, r.Group);
        Assert.Equal("DD - Project Phoenix", r.ProjectName);
    }

    [Fact]
    public void Old_rules_with_a_client_are_client_projects()
    {
        var rules = new RuleSet
        {
            ClientDomains = [new() { Domain = "abc.com.vn", ClientName = "ABC" }],
            Projects = [new() { ProjectName = "Kiểm toán 2024", Pattern = "kiểm toán", ClientName = "ABC" }],   // no Kind
        };
        var r = new ThreadClassifier(rules).Classify(new ClassificationInput(["k@abc.com.vn"], "Kế hoạch kiểm toán", "", ["Inbox"]));
        Assert.Equal("Kiểm toán 2024", r.ProjectName);
    }

    [Fact]
    public async Task Manual_classification_survives_reclassification_until_cleared()
    {
        using var ws = new TempWorkspace();
        ws.Repo.SaveRules(Rules());
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] = [Mail.Msg("1", "Gặp mặt", "an@acmefirm.com", "binh@acmefirm.com", Mar2024, "Họp nội bộ.", "<g1@f>")],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        var id = ws.Repo.QueryThreads().Single().Id;

        ws.Repo.SetThreadClassification([id], ThreadGroup.Project, null, "DD - Project Phoenix", null, "Họp chuẩn bị DD");
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        var t = ws.Repo.GetThread(id)!;
        Assert.True(t.IsManuallyClassified);
        Assert.Equal((ThreadGroup.Project, "DD - Project Phoenix", "Omega", ProjectKind.OneOff), (t.Group, t.ProjectName, t.ClientName, t.ProjectKind));

        ws.Repo.ClearThreadClassification([id]);
        p.Classify(null, CancellationToken.None);
        Assert.Equal(ThreadGroup.Internal, ws.Repo.GetThread(id)!.Group);
        Assert.Contains(ws.Repo.GetAuditLog(), a => a.Action == "classify.manual");
    }

    [Fact]
    public void Rules_with_parties_round_trip_through_the_database_and_excel()
    {
        using var ws = new TempWorkspace();
        ws.Repo.SaveRules(Rules());
        var loaded = ws.Repo.LoadRules();
        var dd = loaded.Projects.Single(x => x.Kind == ProjectKind.OneOff);
        Assert.Equal(2, dd.Parties.Count);
        Assert.Equal(Mar2024, dd.StartUtc);

        var xlsx = Path.Combine(ws.Root, "rules.xlsx");
        RulesExcel.Export(loaded, xlsx);
        var back = RulesExcel.Import(xlsx);
        var dd2 = back.Projects.Single(x => x.Kind == ProjectKind.OneOff);
        Assert.Equal(["omega.com.vn", "delta.vn"], dd2.Parties.Select(x => x.Pattern));
        Assert.Equal(PartyRoles.Target, dd2.Parties[1].Role);
        Assert.Equal(Mar2024.AddMonths(6), dd2.EndUtc);
        Assert.Equal(ProjectKind.Recurring, back.Projects.Single(x => x.ProjectName == "Quyết toán thuế 2023").Kind);
    }

    [Fact]
    public void Migration_turns_old_client_projects_into_recurring_ones()
    {
        using var ws = new TempWorkspace();
        using var c = ws.Repo.Db.Open();
        // An old row (as written before v7) — the migration's UPDATE is re-applied to it here.
        c.Execute("INSERT INTO project_rules(project_name,pattern,is_regex,client_name) VALUES('Kiểm toán','kiểm toán',0,'ABC')");
        c.Execute("UPDATE project_rules SET kind='recurring' WHERE client_name IS NOT NULL AND TRIM(client_name) <> ''");
        Assert.Equal(ProjectKind.Recurring, ws.Repo.LoadRules().Projects.Single().Kind);
    }
}
