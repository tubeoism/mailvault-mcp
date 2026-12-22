using MailVault.Core.Evidence;

namespace MailVault.Core.Ingestion;

/// <summary>
/// An .eml written to a temporary file of its own in the store, not yet at its final path. Building the MIME and hashing
/// happen before the database write transaction; <see cref="Place"/> (a rename) runs inside it, once the transaction has
/// decided that this copy is the one to keep. A copy that turns out to be a duplicate never touches the stored file.
/// </summary>
public sealed class StagedEml(string file, EmlFingerprint fingerprint, Workspace workspace)
{
    private string _file = file;
    private bool _placed;

    public EmlFingerprint Fingerprint { get; } = fingerprint;

    /// <summary>
    /// Moves the file to <paramref name="relativePath"/>; false (and a log line) when that fails. Safe to repeat when the
    /// transaction is retried: a file already in place is checked, because another process may have replaced it meanwhile.
    /// </summary>
    public bool Place(string relativePath)
    {
        var full = workspace.Resolve(relativePath);
        try
        {
            if (_placed && string.Equals(_file, full, StringComparison.OrdinalIgnoreCase))
                return File.Exists(full) && EmlFingerprint.Of(full) == Fingerprint;
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.Move(_file, full, overwrite: true);
            _file = full;
            _placed = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            workspace.Log("ingest", $".eml could not be moved to {relativePath}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Deletes the temporary file when it was not placed.</summary>
    public void Discard()
    {
        if (_placed) return;
        try { File.Delete(_file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // cleaned at the next scan
    }

    /// <summary>Folder of the temporary files, on the same volume as the store so that placing one is a rename.</summary>
    public static string Folder(Workspace workspace) => Path.Combine(workspace.StoreRoot, ".staging");

    /// <summary>Removes what an interrupted scan left. Only under the <see cref="WorkspaceLock"/>: nothing else is ingesting.</summary>
    public static void CleanUp(Workspace workspace)
    {
        try { if (Directory.Exists(Folder(workspace))) Directory.Delete(Folder(workspace), recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            workspace.Log("ingest", $"Temporary .eml files could not be removed: {ex.Message}");
        }
    }
}
