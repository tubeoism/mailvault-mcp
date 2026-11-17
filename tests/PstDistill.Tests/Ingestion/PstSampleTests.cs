using PstDistill.Ingestion;

namespace PstDistill.Tests.Ingestion;

/// <summary>
/// Optional integration test against a real (read-only) PST. Set PSTDISTILL_SAMPLE_PST to a .pst path to enable.
/// Reads at most 50 messages and verifies the source file is left untouched.
/// </summary>
public class PstSampleTests
{
    [Fact]
    public void Reads_sample_pst_without_modifying_it()
    {
        var path = Environment.GetEnvironmentVariable("PSTDISTILL_SAMPLE_PST");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return; // not configured → skipped

        var before = new FileInfo(path);
        var (size, mtime) = (before.Length, before.LastWriteTimeUtc);

        using var src = new PstMailSource(path);
        var folders = src.GetFolders();
        Assert.NotEmpty(folders);
        int n = 0;
        foreach (var r in src.ReadFolder(folders.OrderByDescending(f => f.ItemCount).First(), new HashSet<string>(), CancellationToken.None))
        {
            if (r.Envelope is { } env)
            {
                Assert.False(string.IsNullOrEmpty(env.Message.SourceKey));
                using var ms = new MemoryStream();
                env.WriteEml(ms);
                Assert.True(ms.Length > 0);
            }
            if (++n >= 50) break;
        }

        var after = new FileInfo(path);
        Assert.Equal(size, after.Length);
        Assert.Equal(mtime, after.LastWriteTimeUtc);
    }

    [Fact]
    public void Html_to_text_keeps_blocks_and_drops_scripts()
    {
        var text = HtmlText.ToText("<html><head><style>p{}</style></head><body><p>Kính gửi anh,</p><div>Dòng 2<br>Dòng 3</div><script>x()</script><ul><li>A</li></ul></body></html>");
        Assert.Equal("Kính gửi anh,\nDòng 2\nDòng 3\n- A", PstDistill.Core.Text.TextNormalizer.CleanBody(text));
    }

    [Fact]
    public void Rtf_to_text_handles_codepage_and_unicode()
    {
        var bs = "\\";
        var rtf = "{" + bs + "rtf1" + bs + "ansi" + bs + "ansicpg1252{" + bs + "fonttbl{" + bs + "f0 Arial;}}" + bs + "f0 Caf" + bs + "'e9 "
                  + bs + "u7871?t" + bs + "par Line2}";
        Assert.Equal("Café ết\nLine2", RtfText.ToText(rtf).Trim());
    }
}
