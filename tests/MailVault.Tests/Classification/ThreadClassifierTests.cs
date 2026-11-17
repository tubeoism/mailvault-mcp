using MailVault.Core.Classification;
using MailVault.Core.Domain;

namespace MailVault.Tests.Classification;

public class ThreadClassifierTests
{
    private static RuleSet Rules() => new()
    {
        InternalDomains = [new() { Domain = "acmefirm.com" }],
        ClientDomains =
        [
            new() { Domain = "abc.com.vn", ClientName = "ABC Corp" },
            new() { Domain = "hn.abc.com.vn", ClientName = "ABC Hanoi" },
            new() { Domain = "xyz.com", ClientName = "XYZ Ltd" },
        ],
        Projects =
        [
            new() { ProjectName = "ABC Due Diligence", Pattern = "DD ABC; due diligence", ClientName = "ABC Corp" },
            new() { ProjectName = "Chuyển giá 2024", Pattern = "chuyển giá, transfer pricing" },
            new() { ProjectName = "ERP Rollout", Pattern = @"\bERP[- ]?(rollout|go-live)\b", IsRegex = true },
            new() { ProjectName = "Broken", Pattern = "([unclosed", IsRegex = true },
        ],
        InternalTopics =
        [
            new() { Topic = "HR", Keywords = "nghỉ phép, leave request, bảng lương", FolderKeywords = "HR" },
            new() { Topic = "IT", Keywords = "password, máy in" },
        ],
    };

    private static ClassificationResult Classify(string[] participants, string subject = "", string body = "", string[]? folders = null) =>
        new ThreadClassifier(Rules()).Classify(new ClassificationInput(participants, subject, body, folders ?? ["Inbox"]));

    [Fact]
    public void Client_domain_wins_over_project_keywords()
    {
        var r = Classify(["me@acmefirm.com", "cfo@xyz.com"], "Transfer pricing documentation");
        Assert.Equal(ThreadGroup.Client, r.Group);
        Assert.Equal("XYZ Ltd", r.ClientName);
        Assert.Null(r.ProjectName);   // an internal project never labels client work (→ the client's general folder)
    }

    [Fact]
    public void Most_specific_client_domain_is_chosen_and_subdomains_match()
    {
        Assert.Equal("ABC Hanoi", Classify(["me@acmefirm.com", "ke.toan@hn.abc.com.vn"]).ClientName);
        Assert.Equal("ABC Corp", Classify(["me@acmefirm.com", "boss@hcm.abc.com.vn"]).ClientName);
    }

    [Fact]
    public void Client_scoped_project_only_applies_to_that_client()
    {
        Assert.Equal("ABC Due Diligence", Classify(["x@abc.com.vn"], "DD ABC kickoff").ProjectName);
        Assert.Null(Classify(["x@xyz.com"], "DD ABC kickoff").ProjectName);
    }

    [Fact]
    public void All_internal_with_project_keyword_is_project()
    {
        var r = Classify(["a@acmefirm.com", "b@acmefirm.com"], "RE: Hồ sơ chuyển giá");
        Assert.Equal(ThreadGroup.Project, r.Group);
        Assert.Equal("Chuyển giá 2024", r.ProjectName);
    }

    [Fact]
    public void Regex_project_rule_matches_and_invalid_regex_is_ignored()
    {
        Assert.Equal("ERP Rollout", Classify(["a@acmefirm.com"], "ERP go-live checklist").ProjectName);
        Assert.Equal(ThreadGroup.Internal, Classify(["a@acmefirm.com"], "[unclosed bracket").Group);
    }

    [Fact]
    public void External_non_client_participant_prevents_project_group()
    {
        var r = Classify(["a@acmefirm.com", "someone@gmail.com"], "chuyển giá");
        Assert.Equal(ThreadGroup.Internal, r.Group);
    }

    [Fact]
    public void Internal_topic_by_keyword_folder_or_default()
    {
        Assert.Equal("HR", Classify(["a@acmefirm.com"], "Đơn xin nghỉ phép").InternalTopic);
        Assert.Equal("HR", Classify(["a@acmefirm.com"], "hello", folders: [@"Inbox\HR\2024"]).InternalTopic);
        Assert.Equal("IT", Classify(["a@acmefirm.com"], "Máy in tầng 3 hỏng").InternalTopic);
        Assert.Equal(ThreadClassifier.DefaultInternalTopic, Classify(["a@acmefirm.com"], "Lunch").InternalTopic);
    }

    [Fact]
    public void Keywords_match_whole_words_only()
    {
        // "IT" topic keyword "password" must not match "passwords123" accidentally… but should match "password".
        Assert.Equal("IT", Classify(["a@acmefirm.com"], "Reset password please").InternalTopic);
        Assert.Equal(ThreadClassifier.DefaultInternalTopic, Classify(["a@acmefirm.com"], "passwordless login").InternalTopic);
    }
}
