using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Desktop.Services;
using MailVault.Tests;
using MailVault.Tests.Analysis;

namespace MailVault.Desktop.Tests;

internal static class TestSettings
{
    public static string Folder { get; } = Path.Combine(Path.GetTempPath(), "mailvault-tests", "settings-" + Guid.NewGuid().ToString("N"));

    /// <summary>Before any test runs: no test can read or write the settings.json of the person running them.</summary>
    [ModuleInitializer]
    internal static void Redirect()
    {
        Environment.SetEnvironmentVariable("MAILVAULT_SETTINGS_DIR", Folder);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        };
    }
}

/// <summary>
/// A second STA thread whose dispatcher runs, for view models: what they await comes back to this thread, as in the app.
/// (<see cref="Sta"/> owns the Application and never runs its dispatcher; strings are read from it, which any thread may do.)
/// </summary>
internal static class UiSession
{
    private static readonly Lazy<Dispatcher> Ui = new(Start);

    private static Dispatcher Start()
    {
        Sta.Run(() => { });   // the Application and its strings
        Dispatcher? dispatcher = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        })
        { IsBackground = true, Name = "View model test UI" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return dispatcher!;
    }

    public static Task RunAsync(Func<Task> test) => Ui.Value.InvokeAsync(test).Task.Unwrap();

    /// <summary>Waits (the dispatcher keeps running) until a background load has shown its result.</summary>
    public static async Task Until(Func<bool> done, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(20)) Assert.Fail("Timed out: " + what);
            await Task.Delay(15);
        }
    }
}

/// <summary>Answers the dialogs and records what the user would have seen.</summary>
internal sealed class FakeDialogs : IUiDialogs
{
    public List<string> Infos { get; } = [];
    public List<string> Errors { get; } = [];
    public List<string> Confirms { get; } = [];
    public List<string> Opened { get; } = [];
    /// <summary>Answer to the n-th confirmation (0-based); yes by default.</summary>
    public Func<int, bool> Answer { get; set; } = _ => true;
    public string? Folder { get; set; }
    public int? Choice { get; set; }

    public string? PickFolder(string title, string? initial) => Folder;
    public string? OpenFile(string title, string filter) => null;
    public IReadOnlyList<string> OpenFiles(string title, string filter) => [];
    public string? SaveFile(string title, string filter, string defaultName) => null;
    public bool Confirm(string title, string message)
    {
        Confirms.Add(message);
        return Answer(Confirms.Count - 1);
    }
    public int? Choose(string title, string message, string okText, IReadOnlyList<(string Title, string Description)> options) => Choice;
    public void Info(string title, string message) => Infos.Add(message);
    public void Error(string title, string message) => Errors.Add(message);
    public void OpenPath(string path) => Opened.Add(path);
}

internal static class SampleWorkspace
{
    private static readonly DateTime T = new(2024, 5, 6, 3, 0, 0, DateTimeKind.Utc);

    /// <summary>Two client threads (Delta: 2 emails, ABC: 1) and one internal email; scored by <paramref name="score"/> when given.</summary>
    public static async Task<TempWorkspace> SeedAsync(Func<long, int>? score = null)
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
                Mail.Msg("1", "Hợp đồng dịch vụ", "cfo@delta.vn", "an@acmefirm.com", T, "Dự thảo hợp đồng.", "<h1@d>"),
                Mail.Msg("2", "RE: Hợp đồng dịch vụ", "an@acmefirm.com", "cfo@delta.vn", T.AddHours(3), "Đồng ý.", "<h2@a>", "<h1@d>"),
                Mail.Msg("3", "Quyết toán thuế", "ketoan@abc.com.vn", "an@acmefirm.com", T.AddDays(30), "Nhờ rà soát.", "<c1@b>"),
                Mail.Msg("4", "Lịch họp nội bộ", "an@acmefirm.com", "binh@acmefirm.com", T.AddDays(2), "Họp 9h.", "<n1@a>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        if (score is not null) FakeAgent.AnalyseAll(ws.Repo, score);
        return ws;
    }

    public static AppState Open(TempWorkspace ws) => new(new AppSettings { WorkspaceFolder = ws.Root });
}
