using Dapper;
using MailVault.Core.Agent;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Core.Search;
using MailVault.Core.Semantic;
using MailVault.Core.Setup;
using MailVault.Core.Text;
using MailVault.Tests.Analysis;

namespace MailVault.Tests.Semantic;

/// <summary>
/// Deterministic stand-in for an embedding model: words are mapped to "concepts" (so a Vietnamese term and its English
/// equivalent land on the same dimension), then hashed into a small normalised vector.
/// </summary>
internal sealed class ConceptEmbedder : IEmbeddingProvider
{
    private static readonly Dictionary<string, string> Concepts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chuyển"] = "tp", ["giá"] = "tp", ["transfer"] = "tp", ["pricing"] = "tp", ["liên"] = "tp", ["kết"] = "tp",
        ["hoàn"] = "refund", ["refund"] = "refund", ["thuế"] = "tax", ["tax"] = "tax", ["vat"] = "vat", ["gtgt"] = "vat",
        ["lương"] = "payroll", ["payroll"] = "payroll", ["họp"] = "meeting", ["meeting"] = "meeting",
    };

    public string ModelId => "test/concepts";
    public int Dimensions => 32;
    public int Calls { get; private set; }

    public float[][] Embed(IReadOnlyList<string> texts, bool query)
    {
        Calls += texts.Count;
        return texts.Select(t =>
        {
            var v = new float[Dimensions];
            foreach (var w in t.Split([' ', '\n', ',', '.', ':', '—', '-', '·'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Concepts.TryGetValue(w, out var c)) continue;
                v[(int)((uint)StringComparer.Ordinal.GetHashCode(c) % Dimensions)] += 1;
            }
            v[Dimensions - 1] += 0.05f;   // never the zero vector
            return VectorMath.Normalize(v);
        }).ToArray();
    }
}

public class SemanticTests
{
    private static readonly DateTime T = new(2024, 4, 1, 2, 0, 0, DateTimeKind.Utc);

    private sealed record Env(TempWorkspace Ws, ConceptEmbedder Model) : IDisposable
    {
        public SemanticService Svc => new(Ws.Repo, Model);
        public void Dispose() => Ws.Dispose();
        public long Thread(string subject)
        {
            using var c = Ws.Repo.Db.Open();
            return c.ExecuteScalar<long>("SELECT thread_id FROM emails WHERE subject=@subject", new { subject });
        }
        public void Sql(string sql, object? p = null)
        {
            using var c = Ws.Repo.Db.Open();
            c.Execute(sql, p);
        }
    }

    private static async Task<Env> SeedAsync()
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            ClientDomains = [new() { Domain = "delta.vn", ClientName = "Delta" }],
        });
        var path = Path.Combine(ws.Root, "2024.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Hồ sơ xác định giá giao dịch liên kết", "cfo@delta.vn", "an@acmefirm.com", T, "Nhờ rà soát hồ sơ chuyển giá năm 2023.", "<t1@d>"),
                Mail.Msg("2", "Hoàn thuế GTGT", "cfo@delta.vn", "an@acmefirm.com", T.AddDays(3), "Hồ sơ hoàn thuế GTGT quý 2.", "<t2@d>"),
                Mail.Msg("3", "Lịch họp tuần", "an@acmefirm.com", "binh@acmefirm.com", T.AddDays(4), "Họp 9h.", "<t3@a>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        return new Env(ws, new ConceptEmbedder());
    }

    [Fact]
    public async Task A_thread_document_quotes_the_first_three_emails_up_to_600_characters()
    {
        using var env = await SeedAsync();
        var id = env.Thread("Lịch họp tuần");
        env.Sql("UPDATE emails SET thread_id=@id", new { id });
        env.Sql("INSERT INTO emails(content_hash, subject, normalized_subject, to_list, cc_list, bcc_list, folder_path, body_text, body_delta, sent_utc, thread_id) "
            + "SELECT 'fourth', subject, normalized_subject, to_list, cc_list, bcc_list, folder_path, body_text, 'thư thứ tư', '2030-01-01 00:00:00', thread_id FROM emails LIMIT 1");
        env.Sql("UPDATE emails SET body_delta=''");
        var header = env.Svc.Document(id)![..^(3 * Environment.NewLine.Length)];
        foreach (var length in new[] { 10, 599, 600, 601 })
        {
            env.Sql("UPDATE emails SET body_delta=@b WHERE content_hash<>'fourth'", new { b = new string('x', length) });
            // the same text as built from the whole emails: any difference would compute every vector again
            var bodies = env.Ws.Repo.GetThreadEmails(id).Take(3).Select(e => TextNormalizer.Truncate(e.BodyDelta, 600) + Environment.NewLine);
            Assert.Equal(TextNormalizer.Truncate(header + string.Concat(bodies), SemanticService.DocumentChars), env.Svc.Document(id));
        }
    }

    [Fact]
    public async Task Documents_read_together_are_the_same_as_one_by_one_and_leave_out_missing_threads()
    {
        using var env = await SeedAsync();
        long tp = env.Thread("Hồ sơ xác định giá giao dịch liên kết"), refund = env.Thread("Hoàn thuế GTGT"), meeting = env.Thread("Lịch họp tuần");
        env.Sql("UPDATE threads SET problem_context='Hoàn thuế quý 2.', professional_exchange_json='[\"Đã nộp hồ sơ\"]' WHERE id=@refund", new { refund });
        env.Sql("INSERT INTO thread_insights(thread_id, version, issue, approach, topics, insight_utc) VALUES(@tp, '1', 'Giá giao dịch liên kết', 'So sánh độc lập', 'chuyển giá', '2024-05-01')", new { tp });
        var together = env.Svc.Documents([meeting, tp, 9999, refund]);
        Assert.Equal(new[] { tp, refund, meeting }.Order(), together.Keys.Order());
        Assert.All(together, d => Assert.Equal(env.Svc.Document(d.Key), d.Value));
        var nl = Environment.NewLine;
        Assert.Contains($"Giá giao dịch liên kết{nl}So sánh độc lập{nl}chuyển giá", together[tp]);
        Assert.Contains($"Hoàn thuế quý 2.{nl}Đã nộp hồ sơ", together[refund]);
        Assert.Contains("Họp 9h.", together[meeting]);
        Assert.Null(env.Svc.Document(9999));
    }

    [Fact]
    public async Task Progress_counts_each_kind_of_thread_once()
    {
        using var env = await SeedAsync();
        env.Svc.Run(max: 1);
        env.Sql("INSERT INTO assessments(email_id, thread_id, retention_score, ai_disposition) SELECT id, thread_id, 1, 1 FROM emails WHERE thread_id=@id", new { id = env.Thread("Lịch họp tuần") });
        var embeddedCold = env.Svc.Progress();
        env.Sql("DELETE FROM embeddings");
        var p = env.Svc.Progress();
        Assert.Equal((2, 0, 2, 3, 1), (p.Eligible, p.Embedded, p.Pending, p.TotalThreads, p.ColdPending));
        Assert.Equal(1, embeddedCold.Embedded + (1 - embeddedCold.ColdPending));          // its one vector, whichever thread got it
        env.Sql("UPDATE emails SET purged=1 WHERE thread_id=@id", new { id = env.Thread("Hoàn thuế GTGT") });
        p = env.Svc.Progress();
        Assert.Equal((1, 3, 1), (p.Eligible, p.TotalThreads, p.ColdPending));
        var none = new SemanticService(env.Ws.Repo, null).Progress();
        Assert.Equal((1, 0, 1, 0), (none.Eligible, none.Embedded, none.Pending, none.ColdPending));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(32)]
    [InlineData(100)]
    [InlineData(384)]
    [InlineData(1027)]
    public void The_dot_product_is_the_same_as_adding_one_by_one(int length)
    {
        var r = new Random(7);
        var q = Enumerable.Range(0, length).Select(_ => (float)(r.NextDouble() * 2 - 1)).ToArray();
        var v = Enumerable.Range(0, length).Select(_ => (sbyte)r.Next(-127, 128)).ToArray();
        double expected = 0;
        for (var i = 0; i < length; i++) expected += (double)q[i] * v[i];
        Assert.Equal(expected * 0.01, VectorMath.Dot(q, v, 0.01f), 3);
    }

    [Fact]
    public async Task Vectors_are_computed_once_and_again_only_when_the_thread_text_changes()
    {
        using var env = await SeedAsync();
        Assert.Equal(3, env.Svc.Progress().Pending);
        var first = env.Svc.Run();
        Assert.Equal(3, first.Embedded);
        Assert.Equal(0, first.Remaining);

        var again = env.Svc.Run();
        Assert.Equal(0, again.Embedded);
        Assert.Equal(3, again.Unchanged);

        env.Sql("UPDATE threads SET problem_context='Tư vấn chuyển giá cho Delta.' WHERE id=@id", new { id = env.Thread("Lịch họp tuần") });
        Assert.Equal(1, env.Svc.Run().Embedded);                    // its document changed (now the AI summary)
        using var c = env.Ws.Repo.Db.Open();
        Assert.Equal(3, c.ExecuteScalar<int>("SELECT COUNT(*) FROM embeddings"));
    }

    [Fact]
    public async Task Meaning_finds_a_paraphrase_that_keywords_miss_and_keywords_still_count()
    {
        using var env = await SeedAsync();
        env.Svc.Run();
        var tp = env.Thread("Hồ sơ xác định giá giao dịch liên kết");

        Assert.Empty(new SearchService(env.Ws.Repo).SearchThreads("transfer pricing").Items);   // no shared word

        var byMeaning = env.Svc.SearchThreads("transfer pricing", new SearchFilters());
        var top = byMeaning.Items[0];
        Assert.Equal(tp, top.Thread.ThreadId);
        Assert.Null(top.KeywordRank);
        Assert.Equal(1, top.SemanticRank);
        Assert.StartsWith("≈", top.Thread.Snippet);

        var both = env.Svc.SearchThreads("hoan thue", new SearchFilters());
        var refund = both.Items[0];
        Assert.Equal(env.Thread("Hoàn thuế GTGT"), refund.Thread.ThreadId);
        Assert.Equal(1, refund.KeywordRank);
        Assert.NotNull(refund.SemanticRank);

        var internalOnly = env.Svc.SearchThreads("transfer pricing", new SearchFilters(Group: ThreadGroup.Internal));
        Assert.DoesNotContain(internalOnly.Items, h => h.Thread.ThreadId == tp);           // filters apply to meaning hits too
    }

    [Fact]
    public async Task Threads_entirely_in_the_cold_tier_get_no_vector()
    {
        using var env = await SeedAsync();
        var meeting = env.Thread("Lịch họp tuần");
        env.Sql("INSERT INTO assessments(email_id, thread_id, retention_score, ai_disposition) SELECT id, thread_id, 1, 1 FROM emails WHERE thread_id=@meeting", new { meeting });
        Assert.Equal(2, env.Svc.Run().Embedded);
        Assert.Equal(2, env.Svc.Progress().Eligible);
    }

    [Fact]
    public async Task On_request_threads_entirely_DELETE_get_a_vector_too_and_keep_it()
    {
        using var env = await SeedAsync();
        var meeting = env.Thread("Lịch họp tuần");
        env.Sql("INSERT INTO assessments(email_id, thread_id, retention_score, ai_disposition) SELECT id, thread_id, 1, 1 FROM emails WHERE thread_id=@meeting", new { meeting });
        Assert.Equal(2, env.Svc.Run().Embedded);
        Assert.Equal(1, env.Svc.Progress().ColdPending);

        Assert.Equal(1, env.Svc.Run(includeDeleted: true).Embedded);
        var p = env.Svc.Progress();
        Assert.Equal(0, p.ColdPending);
        Assert.Equal(0, p.Pending);

        env.Svc.Run();                                               // a default run does not drop that vector
        using var c = env.Ws.Repo.Db.Open();
        Assert.Equal(1, c.ExecuteScalar<int>("SELECT COUNT(*) FROM embeddings WHERE ref_id=@meeting", new { meeting }));

        // Found by meaning only when DELETE emails are included.
        Assert.DoesNotContain(env.Svc.SearchThreads("lich hop", new SearchFilters()).Items, h => h.Thread.ThreadId == meeting);
        Assert.Contains(env.Svc.SearchThreads("lich hop", new SearchFilters(IncludeCold: true)).Items, h => h.Thread.ThreadId == meeting);
    }

    [Fact]
    public async Task The_model_shipped_with_the_app_is_used_unless_a_folder_is_set()
    {
        using var env = await SeedAsync();
        var bundled = Path.Combine(env.Ws.Root, "app", "models", SemanticService.BundledModelName);
        Assert.Null(SemanticService.ModelDir(env.Ws.Repo, bundled));                 // not installed: keyword search only
        Directory.CreateDirectory(bundled);
        Assert.Equal(bundled, SemanticService.ModelDir(env.Ws.Repo, bundled));

        var other = Path.Combine(env.Ws.Root, "other-model");
        Directory.CreateDirectory(other);
        env.Ws.Repo.SetSetting(WorkspaceSettings.SemanticModelDir, other);
        Assert.Equal(other, SemanticService.ModelDir(env.Ws.Repo, bundled));          // the setting overrides
    }

    [Fact]
    public async Task Without_a_model_search_stays_keyword_only_with_a_clear_reason()
    {
        using var env = await SeedAsync();
        var ops = new WorkspaceOperations(env.Ws.Repo, env.Ws.Workspace);
        Assert.IsType<SearchPage<ThreadSearchHit>>(ops.Search("hoan thue", scope: "threads").Data);   // auto → keyword
        Assert.Throws<InvalidOperationException>(() => ops.Search("hoan thue", scope: "threads", mode: "semantic"));
        Assert.Throws<ArgumentException>(() => ops.Search("hoan thue", scope: "emails", mode: "semantic"));
        Assert.Contains("semantic.model_dir", Assert.Single(SetupStatus.Compute(env.Ws.Repo).Steps, s => s.Id == SetupStatus.Semantic).Detail);

        // A folder that looks like a model but cannot be loaded: accepted as a setting, reported as not ready.
        var dir = Path.Combine(env.Ws.Root, "models", "fake-e5");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "tokenizer.json"), """{"model":{"type":"Unigram","unk_id":3,"vocab":[["<s>",0],["<pad>",0],["</s>",0],["<unk>",0]]}}""");
        File.WriteAllBytes(Path.Combine(dir, "model.onnx"), [1, 2, 3]);
        Assert.Throws<ArgumentException>(() => WorkspaceSettings.Normalize(WorkspaceSettings.Find("semantic.model_dir"), Path.Combine(env.Ws.Root, "missing")));
        env.Ws.Repo.SetSetting(WorkspaceSettings.SemanticModelDir, WorkspaceSettings.Normalize(WorkspaceSettings.Find("semantic.model_dir"), dir));
        var (provider, problem) = SemanticService.Configured(env.Ws.Repo);
        Assert.Null(provider);
        Assert.Contains("cannot be loaded", problem);
        Assert.False(SemanticService.ForWorkspace(env.Ws.Repo).Progress().ModelReady);
    }

    [Fact]
    public void The_unigram_tokenizer_picks_the_best_segmentation_and_maps_unknown_characters()
    {
        var file = Path.Combine(Path.GetTempPath(), $"tok-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """
            {"model":{"type":"Unigram","unk_id":3,"vocab":[
              ["<s>",0],["<pad>",0],["</s>",0],["<unk>",0],
              ["▁hợp",-1.0],["▁h",-3.0],["ợp",-3.0],["▁đồng",-1.5],["▁",-2.0],["x",-4.0]]}}
            """);
        try
        {
            var tok = UnigramTokenizer.Load(file);
            Assert.Equal([0, 4, 7, 2], tok.Encode("hợp   đồng"));            // "▁hợp" beats "▁h"+"ợp"; spaces collapse
            Assert.Equal([0, 8, 9, 3, 2], tok.Encode("xé"));                 // ▁ x <unk>(é) — NFC/NFKC keeps é as one char
            Assert.Equal(4, tok.Encode(string.Join(' ', Enumerable.Repeat("hợp", 100)), maxLength: 4).Length);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Quantised_vectors_keep_the_cosine_close()
    {
        var rnd = new Random(7);
        var a = VectorMath.Normalize(Enumerable.Range(0, 384).Select(_ => (float)rnd.NextDouble() - 0.5f).ToArray());
        var b = VectorMath.Normalize(a.Select(x => x + ((float)rnd.NextDouble() - 0.5f) * 0.1f).ToArray());
        var exact = a.Zip(b).Sum(p => p.First * p.Second);
        var (q, scale) = VectorMath.Quantize(b);
        Assert.InRange(VectorMath.Dot(a, q, scale), exact - 0.01f, exact + 0.01f);
    }

    /// <summary>Runs only with MAILVAULT_EMBED_MODEL set to a real model folder (e.g. multilingual-e5-small ONNX).</summary>
    [Fact]
    public void A_real_model_ranks_a_related_sentence_above_an_unrelated_one()
    {
        var dir = Environment.GetEnvironmentVariable("MAILVAULT_EMBED_MODEL");
        if (string.IsNullOrWhiteSpace(dir)) return;
        var m = OnnxEmbeddingProvider.Open(dir);
        var q = m.Embed(["hồ sơ xác định giá giao dịch liên kết"], query: true)[0];
        var docs = m.Embed(["Transfer pricing documentation for related-party transactions", "Lịch họp nội bộ thứ Hai"], query: false);
        float Cos(float[] x, float[] y) => x.Zip(y).Sum(p => p.First * p.Second);
        Assert.True(Cos(q, docs[0]) > Cos(q, docs[1]));
    }
}
