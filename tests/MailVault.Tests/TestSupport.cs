using MailVault.Core;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;

namespace MailVault.Tests;

/// <summary>Temporary workspace + migrated state DB, deleted on dispose.</summary>
public sealed class TempWorkspace : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "mailvault-tests", Guid.NewGuid().ToString("N"));
    public Workspace Workspace { get; }
    public Repository Repo { get; }

    public TempWorkspace()
    {
        Workspace = new Workspace(Root);
        Workspace.EnsureCreated();
        var db = new StateDatabase(Workspace.DatabasePath);
        db.Migrate();
        Repo = new Repository(db);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>In-memory mail source used to exercise the pipeline without a PST.</summary>
public sealed class FakeMailSource(string path, Dictionary<string, List<SourceMessage>> folders) : IMailSource
{
    public string Path { get; } = path;
    public int ReadCount { get; private set; }
    public Func<SourceMessage, bool>? FailWhen { get; set; }
    /// <summary>Messages for which the source reports a read error (the read continues).</summary>
    public Func<SourceMessage, bool>? ErrorWhen { get; set; }
    /// <summary>Folders that cannot be listed at all.</summary>
    public HashSet<string> BrokenFolders { get; } = [];
    /// <summary>Extra text in the .eml of a message: two sources rarely hold byte-identical copies of the same email.</summary>
    public Func<SourceMessage, string>? EmlExtra { get; set; }
    /// <summary>Runs just before the .eml of a message is built (another scan storing the same email meanwhile).</summary>
    public Action<SourceMessage>? BeforeEml { get; set; }
    public Dictionary<string, List<SourceMessage>> Folders => folders;

    public IReadOnlyList<SourceFolder> GetFolders() =>
        folders.Select(kv => new SourceFolder(kv.Key, kv.Value.Count, kv.Key)).ToList();

    public IEnumerable<SourceReadResult> ReadFolder(SourceFolder folder, IReadOnlySet<string> skipKeys, CancellationToken ct)
    {
        if (BrokenFolders.Contains(folder.Path))
        {
            yield return new SourceReadResult(null, false, "simulated folder failure", "folder:" + folder.Path, FolderError: true);
            yield break;
        }
        foreach (var m in folders[(string)folder.Handle])
        {
            if (skipKeys.Contains(m.SourceKey)) continue;
            ReadCount++;
            if (FailWhen?.Invoke(m) == true) throw new InvalidOperationException("simulated crash");
            if (ErrorWhen?.Invoke(m) == true)
            {
                yield return new SourceReadResult(null, false, "simulated read error", m.SourceKey);
                continue;
            }
            if (m.MessageClass is { } c && !c.StartsWith("IPM.Note", StringComparison.Ordinal))
            {
                yield return new SourceReadResult(null, true, null, m.SourceKey, c);
                continue;
            }
            yield return new SourceReadResult(new SourceEnvelope(m, s =>
            {
                BeforeEml?.Invoke(m);
                using var w = new StreamWriter(s, leaveOpen: true);
                w.Write($"Subject: {m.Subject}\r\n{EmlExtra?.Invoke(m)}\r\n{m.BodyText}");
            }), false, null, m.SourceKey);
        }
    }

    public void Dispose() { }
}

public sealed class FakeMailSourceFactory : IMailSourceFactory
{
    public Dictionary<string, FakeMailSource> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool CanOpen(string path) => Sources.ContainsKey(path);
    public IMailSource Open(string path) => Sources[path];
}

public static class Mail
{
    public static SourceMessage Msg(string key, string subject, string from, string to, DateTime sentUtc, string body,
        string? msgId = null, string? inReplyTo = null, string folder = "Inbox", string cls = "IPM.Note", string[]? attachments = null) => new()
    {
        SourceKey = key, FolderPath = folder, MessageClass = cls, Subject = subject,
        SenderAddress = from, SenderName = from.Split('@')[0],
        To = [new MailAddressInfo(null, to)], SentDate = new DateTimeOffset(sentUtc, TimeSpan.Zero),
        BodyText = body, MessageId = msgId, InReplyTo = inReplyTo, References = inReplyTo,
        AttachmentNames = attachments ?? [],
    };
}
