using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using MailVault.Core.Analysis;
using MailVault.Core.Data;
using MailVault.Core.Search;
using MailVault.Core.Text;

namespace MailVault.Core.Semantic;

/// <param name="Eligible">Threads that get a vector: live, and not entirely in the cold tier (every assessed email DELETE).</param>
/// <param name="TotalThreads">All threads; TotalThreads − Eligible are skipped on purpose (all DELETE, or every email purged).</param>
/// <param name="ColdPending">Threads entirely DELETE without a vector: computed only on request (Run includeDeleted).</param>
public sealed record SemanticProgress(bool ModelReady, string? Model, string? Problem, int Eligible, int Embedded, int Pending, int TotalThreads = 0,
    int ColdPending = 0)
{
    /// <summary>Threads left out on purpose: every email DELETE (cold tier) or purged.</summary>
    public int Skipped => Math.Max(0, TotalThreads - Eligible);
}

public sealed record SemanticRunResult(int Embedded, int Unchanged, int Remaining, double Seconds);

/// <param name="KeywordRank">Rank in the keyword (BM25) results, 1-based; null when only found by meaning.</param>
/// <param name="SemanticRank">Rank by meaning, 1-based; null when only found by keywords.</param>
/// <param name="Similarity">Cosine similarity of the thread to the question (0-1).</param>
public sealed record HybridHit(ThreadSearchHit Thread, int? KeywordRank, int? SemanticRank, float? Similarity, double Score);

/// <summary>
/// Search by meaning: each thread (subject, client/project, AI insight or summary, else its first emails) gets one vector
/// from a local embedding model; a question is embedded the same way and compared by cosine similarity. Combined with the
/// keyword ranking by Reciprocal Rank Fusion, so exact terms (names, numbers, legal references) and paraphrases both count.
/// </summary>
public sealed class SemanticService(Repository repo, IEmbeddingProvider? provider)
{
    public const string Kind = "thread";
    // DocumentChars: cost grows quickly with length (measured on 8 cores: 300 chars ≈ 110 docs/s, 800 ≈ 30, 2000 ≈ 7.5);
    // subject + the start of the summary carry the topic. Batches are filled from a window sorted by length (less padding).
    public const int RrfK = 60, Candidates = 200, BatchSize = 16, Window = 128, DocumentChars = 800;

    /// <summary>Folder name of the model shipped with the app (multilingual-e5-small, ONNX quantized + tokenizer.json).</summary>
    public const string BundledModelName = "multilingual-e5-small";

    /// <summary>Where the installer puts the shipped model: models/multilingual-e5-small next to the program.</summary>
    public static string BundledModelDir { get; } = Path.Combine(AppContext.BaseDirectory, "models", BundledModelName);

    public const string NoModel = "No embedding model: the model shipped with the app is missing (models\\" + BundledModelName
        + " next to the program) and no folder is set in semantic.model_dir. Keyword search still works.";

    /// <summary>
    /// The model folder: semantic.model_dir when set (advanced override), else the model shipped with the app when it is
    /// there, else null (keyword search only).
    /// </summary>
    public static string? ModelDir(Repository repo) => ModelDir(repo, BundledModelDir);

    internal static string? ModelDir(Repository repo, string bundledDir)
    {
        var dir = Setup.WorkspaceSettings.Get(repo, Setup.WorkspaceSettings.SemanticModelDir);
        if (!string.IsNullOrWhiteSpace(dir)) return dir;
        return Directory.Exists(bundledDir) ? bundledDir : null;
    }

    /// <summary>The configured provider, or null with the reason (no model, or it cannot be loaded).</summary>
    public static (IEmbeddingProvider? Provider, string? Problem) Configured(Repository repo)
    {
        using var perfScope = Diagnostics.Perf.Measure("SemanticService.Configured");
        var dir = ModelDir(repo);
        if (dir is null) return (null, NoModel);
        try { return (OnnxEmbeddingProvider.Open(dir), null); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
        {
            return (null, "The embedding model cannot be loaded: " + ex.Message);
        }
    }

    public static SemanticService ForWorkspace(Repository repo) => new(repo, Configured(repo).Provider);

    /// <summary>
    /// Progress without loading the model (loading takes seconds): ModelReady means the folder holds a model and a tokenizer.
    /// Whether it actually loads shows in <see cref="Configured"/> / <see cref="Progress"/> (semantic_status, search, embed).
    /// </summary>
    public static SemanticProgress Status(Repository repo)
    {
        using var perfScope = Diagnostics.Perf.Measure("SemanticService.Status");
        var dir = ModelDir(repo);
        string? model = null, problem = null;
        if (dir is null) problem = NoModel;
        else
            try { model = OnnxEmbeddingProvider.IdFor(dir, OnnxEmbeddingProvider.Locate(dir).Model); }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { problem = "The embedding model cannot be loaded: " + ex.Message; }
        return Count(repo, model, problem);
    }

    public bool Ready => provider is not null;

    // Threads with at least one email not purged.
    private const string Live = "EXISTS (SELECT 1 FROM emails e INDEXED BY ix_emails_stats WHERE e.purged = 0 AND e.thread_id = t.id)";

    // Threads entirely in the cold tier: every assessed email DELETE.
    private const string Cold = $"""
        (EXISTS (SELECT 1 FROM assessments x WHERE x.thread_id = t.id)
         AND NOT EXISTS (SELECT 1 FROM assessments x WHERE x.thread_id = t.id AND {SqlText.FinalX} = 0))
        """;

    private const string Eligible = Live + " AND NOT " + Cold;

    public SemanticProgress Progress()
    {
        using var perfScope = Diagnostics.Perf.Measure("SemanticService.Progress");
        return Count(repo, provider?.ModelId, provider is null ? Configured(repo).Problem : null);
    }

    private static SemanticProgress Count(Repository repo, string? model, string? problem)
    {
        // One pass: each thread gets one state (0 = no live email, 1/2 = cold, 3/4 = eligible; the even ones have a vector).
        // LIMIT -1 keeps the inner query whole: merged into the outer one, SQLite works the state out again for every total.
        var vector = model is null ? "0" : "EXISTS (SELECT 1 FROM embeddings m WHERE m.kind = @Kind AND m.ref_id = t.id AND m.model = @model)";
        using var c = repo.Db.Open();
        var n = c.QuerySingle<(int Total, int Cold, int Waiting, int Embedded)>($"""
            SELECT COUNT(*), COALESCE(SUM(state = 1), 0), COALESCE(SUM(state = 3), 0), COALESCE(SUM(state = 4), 0) FROM
              (SELECT CASE WHEN NOT {Live} THEN 0 ELSE CASE WHEN {Cold} THEN 1 ELSE 3 END + {vector} END AS state FROM threads t LIMIT -1)
            """, new { Kind, model });
        return model is null
            ? new SemanticProgress(false, null, problem, n.Waiting, 0, n.Waiting, n.Total)
            : new SemanticProgress(true, model, null, n.Waiting + n.Embedded, n.Embedded, n.Waiting, n.Total, n.Cold);
    }

    /// <summary>
    /// Embeds the threads with no vector or whose text changed (all, or the first <paramref name="max"/>). By default threads
    /// entirely DELETE are skipped; <paramref name="includeDeleted"/> embeds them too (they are found only with include_cold).
    /// </summary>
    public SemanticRunResult Run(int? max = null, IProgress<Ingestion.PipelineProgress>? progress = null, CancellationToken ct = default,
        bool includeDeleted = false)
    {
        var p = provider ?? throw new InvalidOperationException(Configured(repo).Problem ?? "No embedding model.");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        List<(long Id, string? Hash)> candidates;
        using (var c = repo.Db.Open())
            candidates = c.Query<(long, string?)>($"""
                SELECT t.id, m.content_hash FROM threads t
                LEFT JOIN embeddings m ON m.kind = @Kind AND m.ref_id = t.id AND m.model = @model
                WHERE {(includeDeleted ? Live : Eligible)} ORDER BY m.id IS NOT NULL, t.last_sent_utc DESC
                """, new { Kind, model = p.ModelId }).ToList();
        int embedded = 0, unchanged = 0;
        var batch = new List<(long Id, string Text, string Hash)>();
        void Flush()
        {
            if (batch.Count == 0) return;
            batch.Sort((x, y) => x.Text.Length.CompareTo(y.Text.Length));
            var vectors = new List<float[]>(batch.Count);
            for (int s = 0; s < batch.Count; s += BatchSize)
                vectors.AddRange(p.Embed(batch.Skip(s).Take(BatchSize).Select(b => b.Text).ToList(), query: false));
            using var c = repo.Db.Open();
            using var tx = c.BeginTransaction();
            for (int i = 0; i < batch.Count; i++)
            {
                var (sq, scale) = VectorMath.Quantize(vectors[i]);
                var q = new byte[sq.Length];
                Buffer.BlockCopy(sq, 0, q, 0, sq.Length);
                c.Execute("""
                    INSERT INTO embeddings(kind, ref_id, model, content_hash, dim, scale, vector, created_utc)
                    VALUES(@Kind, @id, @model, @hash, @dim, @scale, @vector, @now)
                    ON CONFLICT(kind, ref_id, model) DO UPDATE SET content_hash=excluded.content_hash, dim=excluded.dim,
                      scale=excluded.scale, vector=excluded.vector, created_utc=excluded.created_utc
                    """, new { Kind, id = batch[i].Id, model = p.ModelId, hash = batch[i].Hash, dim = q.Length, scale, vector = q, now = DateTime.UtcNow }, tx);
            }
            tx.Commit();
            embedded += batch.Count;
            batch.Clear();
        }
        IReadOnlyDictionary<long, string> documents = new Dictionary<long, string>();
        for (int i = 0; i < candidates.Count && (max is null || embedded + batch.Count < max); i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i % Window == 0) documents = Documents(candidates.Skip(i).Take(Window).Select(x => x.Id).ToList());
            var (id, oldHash) = candidates[i];
            if (!documents.TryGetValue(id, out var text)) continue;
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
            if (hash == oldHash) { unchanged++; continue; }
            batch.Add((id, text, hash));
            if (batch.Count >= Window) Flush();
            if (i % 64 == 0) progress?.Report(new Ingestion.PipelineProgress("embed", "Computing meaning vectors", i, candidates.Count));
        }
        Flush();
        // Vectors of threads that no longer exist or whose emails were all purged only cost memory at search time.
        using (var c = repo.Db.Open())
            c.Execute("""
                DELETE FROM embeddings WHERE kind = @Kind AND model = @model AND ref_id NOT IN
                  (SELECT t.id FROM threads t WHERE EXISTS (SELECT 1 FROM emails e INDEXED BY ix_emails_stats WHERE e.purged = 0 AND e.thread_id = t.id))
                """, new { Kind, model = p.ModelId });
        VectorIndex.Invalidate(repo.Db.Path);
        if (embedded > 0) repo.RecordAudit("semantic.embed", "threads", "", $"{embedded} vector(s), model {p.ModelId}" + (includeDeleted ? ", DELETE threads included" : ""));
        return new SemanticRunResult(embedded, unchanged, Progress().Pending, sw.Elapsed.TotalSeconds);
    }

    /// <summary>The text that represents a thread: what it is about, preferring the AI's reading of it.</summary>
    internal string? Document(long threadId) => Documents([threadId]).GetValueOrDefault(threadId);

    private sealed class DocumentRow
    {
        public long Id { get; set; }
        public string Subject { get; set; } = "";
        public string? ClientName { get; set; }
        public string? ProjectName { get; set; }
        public string? ProblemContext { get; set; }
        public string? ProfessionalExchangeJson { get; set; }
        public string? Issue { get; set; }
        public string? Approach { get; set; }
        public string? Outcome { get; set; }
        public string? Topics { get; set; }
    }

    /// <summary>
    /// The texts of several threads in two queries (a thread that is gone is absent). Any change to a text changes its hash
    /// and so computes the vector again.
    /// </summary>
    internal IReadOnlyDictionary<long, string> Documents(IReadOnlyList<long> threadIds)
    {
        using var c = repo.Db.Open();
        var rows = c.Query<DocumentRow>("""
            SELECT t.id, t.subject, t.client_name, t.project_name, t.problem_context, t.professional_exchange_json,
                   i.issue, i.approach, i.outcome, i.topics
            FROM threads t LEFT JOIN thread_insights i ON i.thread_id = t.id WHERE t.id IN @threadIds
            """, new { threadIds }).ToList();
        // The first three emails of the threads the AI has not read. One character more than is used, so a cut text ends the
        // same way as before and keeps its hash.
        var unread = rows.Where(t => t.Issue is null && t.ProblemContext is null).Select(t => t.Id).ToList();
        var bodies = unread.Count == 0 ? null : c.Query<(long ThreadId, string? Body)>("""
            SELECT thread_id, substr(body_delta, 1, 601) FROM emails WHERE id IN
              (SELECT id FROM (SELECT id, ROW_NUMBER() OVER (PARTITION BY thread_id ORDER BY sent_utc, id) AS n
                               FROM emails INDEXED BY ix_emails_people WHERE purged=0 AND thread_id IN @unread) WHERE n <= 3)
            ORDER BY thread_id, sent_utc, id
            """, new { unread }).ToLookup(x => x.ThreadId, x => x.Body);
        return rows.ToDictionary(t => t.Id, t =>
        {
            var sb = new StringBuilder();
            sb.AppendLine(t.Subject);
            if (t.ClientName is not null || t.ProjectName is not null) sb.AppendLine(string.Join(" · ", new[] { t.ClientName, t.ProjectName }.Where(x => x is not null)));
            if (t.Issue is not null)
            {
                sb.AppendLine(t.Issue);
                if (t.Approach is not null) sb.AppendLine(t.Approach);
                if (t.Outcome is not null) sb.AppendLine(t.Outcome);
                if (t.Topics is { Length: > 0 }) sb.AppendLine(t.Topics);
            }
            else if (t.ProblemContext is not null)
            {
                sb.AppendLine(t.ProblemContext);
                foreach (var b in AnalysisValidator.ParseExchange(t.ProfessionalExchangeJson)) sb.AppendLine(b);
            }
            else
                foreach (var body in bodies![t.Id]) sb.AppendLine(TextNormalizer.Truncate(body, 600));
            return TextNormalizer.Truncate(sb.ToString(), DocumentChars);
        });
    }

    /// <summary>Threads closest in meaning to <paramref name="question"/> (best first).</summary>
    public IReadOnlyList<(long ThreadId, float Similarity)> Nearest(string question, int k = Candidates, IReadOnlySet<long>? within = null)
    {
        var p = provider ?? throw new InvalidOperationException(Configured(repo).Problem ?? "No embedding model.");
        if (string.IsNullOrWhiteSpace(question)) throw new ArgumentException("Ask something to look for.");
        var q = p.Embed([question], query: true)[0];
        return VectorIndex.For(repo, p.ModelId).Top(q, k, within);
    }

    /// <summary>
    /// Keyword and meaning rankings fused (RRF). With <paramref name="semantic"/> false (or no model) it is the keyword
    /// ranking; with <paramref name="keyword"/> false, meaning only.
    /// </summary>
    public SearchPage<HybridHit> SearchThreads(string query, SearchFilters filters, bool keyword = true, bool semantic = true, int limit = 20, int offset = 0)
    {
        semantic &= provider is not null;
        if (!keyword && !semantic) throw new InvalidOperationException(Configured(repo).Problem ?? "No embedding model.");
        var search = new SearchService(repo);
        var kw = new List<ThreadSearchHit>();
        string fts = "";
        if (keyword)
        {
            try
            {
                var page = search.SearchThreads(query, filters, SearchSort.Relevance, Candidates, 0);
                kw.AddRange(page.Items);
                fts = page.Query;
            }
            catch (ArgumentException) when (semantic) { /* e.g. only excluded words: rely on meaning */ }
        }
        var sem = new List<(ThreadSearchHit Hit, float Sim)>();
        if (semantic)
        {
            var near = Nearest(query, Candidates);
            var hits = search.ThreadHits(near.Select(n => n.ThreadId).ToList(), filters).ToDictionary(h => h.ThreadId);
            sem.AddRange(near.Where(n => hits.ContainsKey(n.ThreadId)).Select(n => (hits[n.ThreadId], n.Similarity)));
        }
        var fused = new Dictionary<long, (ThreadSearchHit Hit, int? K, int? S, float? Sim, double Score)>();
        for (int i = 0; i < kw.Count; i++)
            fused[kw[i].ThreadId] = (kw[i], i + 1, null, null, 1.0 / (RrfK + i + 1));
        for (int i = 0; i < sem.Count; i++)
        {
            var (hit, sim) = sem[i];
            var add = 1.0 / (RrfK + i + 1);
            fused[hit.ThreadId] = fused.TryGetValue(hit.ThreadId, out var f) ? (f.Hit, f.K, i + 1, sim, f.Score + add) : (hit, null, i + 1, sim, add);
        }
        var ordered = fused.Values.OrderByDescending(x => x.Score).ToList();
        var pageItems = ordered.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, SearchService.MaxPage)).ToList();
        var snippets = MeaningSnippets(pageItems.Where(x => string.IsNullOrEmpty(x.Hit.Snippet)).Select(x => x.Hit.ThreadId).ToList());
        var items = pageItems.Select(x => new HybridHit(
            string.IsNullOrEmpty(x.Hit.Snippet) && snippets.TryGetValue(x.Hit.ThreadId, out var s) ? x.Hit with { Snippet = s } : x.Hit,
            x.K, x.S, x.Sim is { } v ? MathF.Round(v, 3) : null, Math.Round(x.Score, 5))).ToList();
        return new SearchPage<HybridHit>(fts, ordered.Count, Math.Max(0, offset), items, search.IndexComplete);
    }

    /// <summary>For threads found by meaning only: the start of their insight or AI summary.</summary>
    private Dictionary<long, string> MeaningSnippets(IReadOnlyList<long> ids)
    {
        if (ids.Count == 0) return [];
        using var c = repo.Db.Open();
        return c.Query<(long Id, string? Text)>("""
            SELECT t.id, COALESCE(i.issue, t.problem_context, '') FROM threads t LEFT JOIN thread_insights i ON i.thread_id = t.id WHERE t.id IN @ids
            """, new { ids }).ToDictionary(x => x.Id, x => "≈ " + TextNormalizer.Truncate((x.Text ?? "").Replace('\n', ' '), 220));
    }
}

/// <summary>
/// The quantised thread vectors of one database and model, kept in memory for brute-force cosine search (about 400 bytes
/// per thread). Reloaded when the stored vectors change (count or newest timestamp).
/// </summary>
internal sealed class VectorIndex
{
    private static readonly ConcurrentDictionary<string, VectorIndex> Loaded = new(StringComparer.OrdinalIgnoreCase);

    private readonly long[] _ids;
    private readonly sbyte[] _values;
    private readonly float[] _scales;
    private readonly int _dim;
    private readonly (int Count, string? Newest) _stamp;

    private VectorIndex(long[] ids, sbyte[] values, float[] scales, int dim, (int, string?) stamp)
    {
        _ids = ids; _values = values; _scales = scales; _dim = dim; _stamp = stamp;
    }

    public static void Invalidate(string dbPath)
    {
        foreach (var key in Loaded.Keys.Where(k => k.StartsWith(dbPath + "|", StringComparison.OrdinalIgnoreCase))) Loaded.TryRemove(key, out _);
    }

    private static readonly Lock Loading = new();

    public static VectorIndex For(Repository repo, string model)
    {
        var key = repo.Db.Path + "|" + model;
        // one at a time: two searches at once would each load every vector
        lock (Loading) return Load(repo, model, key);
    }

    private static VectorIndex Load(Repository repo, string model, string key)
    {
        using var c = repo.Db.Open();
        var stamp = c.QuerySingle<(int, string?)>("SELECT COUNT(*), MAX(created_utc) FROM embeddings WHERE kind=@kind AND model=@model",
            new { kind = SemanticService.Kind, model });
        if (Loaded.TryGetValue(key, out var idx) && idx._stamp == stamp) return idx;
        var rows = c.Query<(long RefId, int Dim, double Scale, byte[] Vector)>("SELECT ref_id, dim, scale, vector FROM embeddings WHERE kind=@kind AND model=@model",
            new { kind = SemanticService.Kind, model }).ToList();
        var dim = rows.Count == 0 ? 0 : rows[0].Dim;
        var values = new sbyte[rows.Count * dim];
        var ids = new long[rows.Count];
        var scales = new float[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            ids[i] = rows[i].RefId;
            scales[i] = (float)rows[i].Scale;
            Buffer.BlockCopy(rows[i].Vector, 0, values, i * dim, Math.Min(dim, rows[i].Vector.Length));
        }
        idx = new VectorIndex(ids, values, scales, dim, stamp);
        Loaded[key] = idx;
        return idx;
    }

    public IReadOnlyList<(long Id, float Similarity)> Top(float[] query, int k, IReadOnlySet<long>? within)
    {
        if (_ids.Length == 0 || query.Length != _dim) return [];
        var best = new PriorityQueue<(long, float), float>();
        var span = _values.AsSpan();
        for (int i = 0; i < _ids.Length; i++)
        {
            if (within is not null && !within.Contains(_ids[i])) continue;
            var s = VectorMath.Dot(query, span.Slice(i * _dim, _dim), _scales[i]);
            if (best.Count < k) best.Enqueue((_ids[i], s), s);
            else if (s > best.Peek().Item2) { best.Dequeue(); best.Enqueue((_ids[i], s), s); }
        }
        var list = new List<(long, float)>(best.Count);
        while (best.Count > 0) list.Add(best.Dequeue());
        list.Reverse();
        return list;
    }

    internal static string Describe(long count) => count.ToString("N0", CultureInfo.InvariantCulture);
}
