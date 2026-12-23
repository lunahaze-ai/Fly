namespace FlickFile;

/// <summary>What is on the clipboard, judged by format names alone, so the clipboard need not be opened.</summary>
internal readonly record struct ClipboardState(bool Ours, bool Deskflow, bool Files, bool Content);

internal enum ClipboardAction { None, Restore, LocalFiles, LocalOther }

/// <summary>
/// Decides what a clipboard change means.
///
/// Deskflow 1.26 shares only text, images and HTML. When files are copied on one computer it empties the clipboard
/// on the other, and it does so again on every screen switch. It marks what it writes with a "Deskflow Ownership"
/// format. So a marked clipboard without content means "the latest copy was something Deskflow can't carry", which is
/// exactly when the held files belong there. FlickFile's own writes carry the same mark: otherwise Deskflow would take
/// them for a new local copy and empty the other computer's clipboard.
///
/// A marked clipboard with content doesn't drop the held files: during a switch Deskflow can briefly show an older text
/// before emptying the clipboard. When the text really is newer, the other computer sends ClipClear.
/// </summary>
internal sealed class ClipboardPolicy
{
    /// <summary>The files of the latest copy: local originals, or received ones in staging.</summary>
    public IReadOnlyList<string>? Held { get; private set; }

    public void Hold(IReadOnlyList<string> files) => Held = files;
    public void Drop() => Held = null;

    public ClipboardAction OnChange(ClipboardState s)
    {
        if (s.Ours) return ClipboardAction.None;
        if (s.Deskflow) return !s.Content && Held is not null ? ClipboardAction.Restore : ClipboardAction.None;
        Held = null;
        return s.Files ? ClipboardAction.LocalFiles : ClipboardAction.LocalOther;
    }
}
