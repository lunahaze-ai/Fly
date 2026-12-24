namespace Fly;

/// <summary>What is on the clipboard, judged by format names alone, so the clipboard need not be opened.</summary>
internal readonly record struct ClipboardState(bool Ours, bool Deskflow, bool Files, bool Content);

internal enum ClipboardAction { None, Restore, LocalFiles, LocalOther }

/// <summary>
/// Decides what a clipboard change means.
///
/// Deskflow 1.26 shares only text, images and HTML. When files are copied on one computer it empties the clipboard
/// on the other, and it does so again on every screen switch. It marks what it writes with a "Deskflow Ownership"
/// format. So a marked clipboard without content means "the latest copy was something Deskflow can't carry", which is
/// exactly when the held files belong there. Fly's own writes carry the same mark: otherwise Deskflow would take
/// them for a new local copy and empty the other computer's clipboard.
///
/// Text, HTML and pictures that Fly received are held in the same way, for when Deskflow can't carry them (too large).
///
/// A marked clipboard with content doesn't drop what is held: during a switch Deskflow can briefly show an older text
/// before emptying the clipboard. When the text really is newer, the other computer sends ClipClear.
/// </summary>
internal sealed class ClipboardPolicy
{
    /// <summary>The files of the latest copy: local originals, or received ones in staging.</summary>
    public IReadOnlyList<string>? Held { get; private set; }

    /// <summary>Text, HTML or a picture received from the other computer, when that is the latest copy.</summary>
    public ClipContent? HeldContent { get; private set; }

    public void Hold(IReadOnlyList<string> files) => (Held, HeldContent) = (files, null);
    public void Hold(ClipContent content) => (Held, HeldContent) = (null, content);
    public void Drop() => (Held, HeldContent) = (null, null);

    public ClipboardAction OnChange(ClipboardState s)
    {
        if (s.Ours) return ClipboardAction.None;
        if (s.Deskflow) return !s.Content && (Held is not null || HeldContent is not null) ? ClipboardAction.Restore : ClipboardAction.None;
        Drop();
        return s.Files ? ClipboardAction.LocalFiles : ClipboardAction.LocalOther;
    }
}
