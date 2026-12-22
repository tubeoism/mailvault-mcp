using System.Globalization;
using Dapper;
using MailVault.Core.Data;
using MailVault.Core.Search;

namespace MailVault.Core.Knowledge;

public sealed record ServiceLine(string Name, string Keywords, string FolderKeywords, string? Note, long Threads);

/// <summary>
/// The firm's service lines (practice areas such as tax, audit, M&amp;A, legal). A thread belongs to a service line through
/// its keywords (rule), the AI insight pass (ai) or by hand (manual); a thread may belong to several.
/// </summary>
public sealed class ServiceLineService(Repository repo)
{
    public const int MaxKeywords = 60;

    public IReadOnlyList<ServiceLine> List()
    {
        using var c = repo.Db.Open();
        return c.Query<Rows.ServiceLineRow>("""
            SELECT s.name, s.keywords, s.folder_keywords AS folderkeywords, s.note,
                   CAST((SELECT COUNT(DISTINCT thread_id) FROM thread_service_lines x WHERE x.service_line = s.name COLLATE NOCASE) AS INTEGER) AS threads
            FROM service_lines s ORDER BY s.name
            """).Select(r => r.ToRecord()).ToList();
    }

    public IReadOnlyList<string> Names()
    {
        using var c = repo.Db.Open();
        return c.Query<string>("SELECT name FROM service_lines ORDER BY name").ToList();
    }

    /// <summary>Creates or updates a service line and re-applies its keyword rule to every thread.</summary>
    public ServiceLine Upsert(string name, string? keywords, string? folderKeywords, string? note)
    {
        name = (name ?? "").Trim();
        if (name.Length is 0 or > 80) throw new ArgumentException("Service line name must be 1-80 characters.");
        var kw = Clean(keywords);
        var fk = Clean(folderKeywords);
        using (var c = repo.Db.Open())
        {
            var exists = c.ExecuteScalar<long?>("SELECT id FROM service_lines WHERE LOWER(TRIM(name))=LOWER(@name)", new { name });
            if (exists is { } id)
            {
                var old = c.QuerySingle<string>("SELECT name FROM service_lines WHERE id=@id", new { id });
                c.Execute("UPDATE service_lines SET name=@name, keywords=@kw, folder_keywords=@fk, note=COALESCE(@note, note) WHERE id=@id",
                    new { name, kw, fk, note = Blank(note), id });
                if (old != name) c.Execute("UPDATE thread_service_lines SET service_line=@name WHERE service_line=@old COLLATE NOCASE", new { name, old });
            }
            else c.Execute("INSERT INTO service_lines(name, keywords, folder_keywords, note) VALUES(@name, @kw, @fk, @note)",
                new { name, kw, fk, note = Blank(note) });
        }
        repo.RecordAudit("service_line.upsert", "service_line", name, $"keywords: {kw}; folders: {fk}");
        ApplyRules(name);
        return List().First(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public bool Remove(string name)
    {
        using var c = repo.Db.Open();
        var n = c.Execute("DELETE FROM service_lines WHERE LOWER(TRIM(name))=LOWER(TRIM(@name))", new { name });
        c.Execute("DELETE FROM thread_service_lines WHERE service_line=@name COLLATE NOCASE", new { name });
        if (n > 0) repo.RecordAudit("service_line.remove", "service_line", name);
        return n > 0;
    }

    /// <summary>
    /// Recomputes the keyword (rule) membership of one service line, or of all: a thread matches when its subject, AI
    /// summary or any of its emails contains one of the keywords (full-text index), or its Outlook folder one of the folder keywords.
    /// </summary>
    public int ApplyRules(string? only = null)
    {
        var lines = List().Where(s => only is null || string.Equals(s.Name, only, StringComparison.OrdinalIgnoreCase)).ToList();
        using var c = repo.Db.Open();
        using var tx = c.BeginTransaction();
        if (only is null) c.Execute("DELETE FROM thread_service_lines WHERE source='rule'", transaction: tx);
        else c.Execute("DELETE FROM thread_service_lines WHERE source='rule' AND service_line=@only COLLATE NOCASE", new { only }, tx);
        var total = 0;
        foreach (var s in lines)
        {
            var terms = Split(s.Keywords);
            if (terms.Count > 0)
            {
                var q = string.Join(" OR ", terms.Select(t => "(" + SearchQuery.Build(t) + ")"));
                total += c.Execute("""
                    INSERT OR IGNORE INTO thread_service_lines(thread_id, service_line, source)
                    SELECT DISTINCT e.thread_id, @name, 'rule' FROM email_fts JOIN emails e ON e.id = email_fts.rowid
                    WHERE email_fts MATCH @q AND e.purged = 0 AND e.thread_id IS NOT NULL
                    UNION
                    SELECT rowid, @name, 'rule' FROM thread_fts WHERE thread_fts MATCH @q
                    """, new { name = s.Name, q }, tx);
            }
            foreach (var f in Split(s.FolderKeywords))
                total += c.Execute("""
                    INSERT OR IGNORE INTO thread_service_lines(thread_id, service_line, source)
                    SELECT DISTINCT thread_id, @name, 'rule' FROM emails WHERE purged = 0 AND thread_id IS NOT NULL AND folder_path LIKE @f ESCAPE '!'
                    """, new { name = s.Name, f = Data.SqlText.Contains(f) }, tx);
        }
        tx.Commit();
        return total;
    }

    /// <summary>Manual membership: add, remove or replace (replace = the given lines only, as manual entries).</summary>
    public int SetManual(IReadOnlyCollection<long> threadIds, IReadOnlyCollection<string> lines, string mode)
    {
        if (threadIds.Count == 0) throw new ArgumentException("Give threadIds.");
        var known = Names().ToDictionary(n => n, StringComparer.OrdinalIgnoreCase);
        var unknown = lines.Where(l => !known.ContainsKey(l.Trim())).ToList();
        if (unknown.Count > 0) throw new ArgumentException($"Unknown service line(s): {string.Join(", ", unknown)}. Known: {string.Join(", ", known.Keys)}.");
        var names = lines.Select(l => known[l.Trim()]).Distinct().ToList();
        var m = (mode ?? "add").Trim().ToLowerInvariant();
        if (m is not ("add" or "remove" or "replace")) throw new ArgumentException("mode must be add, remove or replace.");
        using var c = repo.Db.Open();
        using var tx = c.BeginTransaction();
        var n = 0;
        foreach (var t in threadIds)
        {
            if (m == "replace") n += c.Execute("DELETE FROM thread_service_lines WHERE thread_id=@t", new { t }, tx);
            foreach (var name in names)
                n += m == "remove"
                    ? c.Execute("DELETE FROM thread_service_lines WHERE thread_id=@t AND service_line=@name COLLATE NOCASE", new { t, name }, tx)
                    : c.Execute("INSERT OR IGNORE INTO thread_service_lines(thread_id, service_line, source) VALUES(@t, @name, 'manual')", new { t, name }, tx);
        }
        Repository.Audit(c, tx, "service_line.manual", "thread", string.Join(',', threadIds), $"{m}: {string.Join(", ", names)}");
        tx.Commit();
        return n;
    }

    public IReadOnlyList<string> ForThread(long threadId)
    {
        using var c = repo.Db.Open();
        return c.Query<string>("SELECT DISTINCT service_line FROM thread_service_lines WHERE thread_id=@threadId ORDER BY 1", new { threadId }).ToList();
    }

    internal static List<string> Split(string? s) =>
        (s ?? "").Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.Any(char.IsLetterOrDigit)).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxKeywords).ToList();

    private static string Clean(string? s) => string.Join(", ", Split(s));

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>A starting taxonomy the onboarding skill offers (the user picks and edits).</summary>
    public static IReadOnlyList<(string Name, string Keywords)> Suggested { get; } =
    [
        ("Thuế TNDN", "thuế TNDN, thu nhập doanh nghiệp, CIT, quyết toán thuế TNDN"),
        ("Thuế GTGT", "thuế GTGT, giá trị gia tăng, VAT, hoàn thuế GTGT"),
        ("Thuế TNCN", "thuế TNCN, thu nhập cá nhân, PIT, quyết toán TNCN"),
        ("Thuế nhà thầu", "thuế nhà thầu, FCT, nhà thầu nước ngoài"),
        ("Chuyển giá", "chuyển giá, giao dịch liên kết, transfer pricing, hồ sơ xác định giá"),
        ("Hải quan", "hải quan, thuế nhập khẩu, HS code, customs"),
        ("Kiểm toán", "kiểm toán, báo cáo kiểm toán, audit"),
        ("Kế toán & BCTC", "báo cáo tài chính, BCTC, sổ sách kế toán, bookkeeping"),
        ("M&A / Due diligence", "due diligence, DD, M&A, mua bán sáp nhập, thẩm định"),
        ("Pháp lý doanh nghiệp", "giấy chứng nhận đầu tư, IRC, ERC, đăng ký kinh doanh, điều lệ"),
        ("Lao động & BHXH", "bảo hiểm xã hội, BHXH, hợp đồng lao động, giấy phép lao động"),
        ("Kiểm tra / thanh tra thuế", "thanh tra thuế, kiểm tra thuế, biên bản kiểm tra, quyết định truy thu"),
    ];

    internal static string Today => DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
