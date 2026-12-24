namespace Fly;

/// <summary>The system clipboard, as far as copied files are concerned. UI thread only.</summary>
internal interface IFileClipboard : IDisposable
{
    event Action? Changed;
    /// <summary>Changes with every change of the clipboard.</summary>
    uint Sequence { get; }
    ClipboardState State { get; }
    /// <summary>
    /// True on Linux: file managers also offer the paths as text, which Deskflow would carry over and put in the place
    /// of the files. So Fly takes over a copy it shares and offers the files only.
    /// </summary>
    bool TakesOverCopies { get; }
    /// <summary>The copied files, or null for a cut or when something else is there by now.</summary>
    Task<List<string>?> ReadFilesAsync();
    /// <summary>Puts files on the clipboard, unless it changes first (when a sequence number is given).</summary>
    Task<bool> WriteFilesAsync(IReadOnlyList<string> files, uint? onlyIfSequence = null);
}
