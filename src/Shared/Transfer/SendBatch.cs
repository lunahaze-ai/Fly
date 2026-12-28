namespace Fly;

/// <summary>The files and folders to send, listed once. Folders go as individual files with relative paths.</summary>
internal sealed class SendBatch
{
    private SendBatch(Guid id, Offer offer, List<string> sources, string title) => (Id, Offer, Sources, Title) = (id, offer, sources, title);

    public Guid Id { get; }
    public Offer Offer { get; }
    /// <summary>Full source paths, in the same order as the offer's items.</summary>
    public List<string> Sources { get; }
    public string Title { get; }
    /// <summary>See <see cref="Fly.Offer"/>.</summary>
    public int Age { get; set; }

    public static SendBatch Create(BatchKind kind, IEnumerable<string> paths, CancellationToken ct = default, Guid? id = null, int age = 0)
    {
        var picked = paths.ToList();
        var items = new List<OfferItem>();
        var sources = new List<string>();
        var used = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var tops = new List<string>();
        foreach (var raw in picked)
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            bool dir = Directory.Exists(path);
            if (!dir && !File.Exists(path)) throw new TransferException($"Not found: {raw}");
            var name = Path.GetFileName(path);
            if (name.Length == 0) name = OperatingSystem.IsWindows() ? $"Drive {path[0]}" : "Computer";
            name = UniqueName(name, dir, n => !used.Add(n));
            tops.Add(name);
            if (dir) AddFolder(new DirectoryInfo(path), name);
            else AddFile(new FileInfo(path), name);
        }
        if (items.Count == 0) throw new TransferException("Nothing to send.");
        var title = tops.Count == 1 ? tops[0] : $"{tops.Count} items";
        return new SendBatch(id ?? Guid.NewGuid(), new Offer(kind, items), sources, title) { Age = age };

        void AddFile(FileInfo f, string rel)
        {
            bool exec = false;
            if (!OperatingSystem.IsWindows())
            {
                if (f.LinkTarget is not null) // send what the link points to
                {
                    if (f.ResolveLinkTarget(true) is not FileInfo { Exists: true } target) return;
                    f = target;
                }
                if (!Platform.IsPlainFile(f.FullName)) return; // reading a pipe or a device could wait forever
                exec = (f.UnixFileMode & UnixFileMode.UserExecute) != 0;
            }
            items.Add(new OfferItem(rel, f.Length, f.LastWriteTimeUtc.Ticks, false, exec));
            sources.Add(f.FullName);
        }

        void AddFolder(DirectoryInfo d, string rel)
        {
            ct.ThrowIfCancellationRequested();
            items.Add(new OfferItem(rel, 0, 0, true));
            sources.Add(d.FullName);
            foreach (var e in d.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }).OrderBy(e => e.Name, StringComparer.Ordinal)) // always the same order, so that a transfer can continue later
            {
                if (e is DirectoryInfo sub)
                {
                    if (sub.LinkTarget is null) AddFolder(sub, $"{rel}/{sub.Name}"); // links could loop
                }
                else AddFile((FileInfo)e, $"{rel}/{e.Name}");
            }
        }
    }

    /// <summary>report.docx, report (1).docx, report (2).docx, ...</summary>
    public static string UniqueName(string name, bool dir, Func<string, bool> taken)
    {
        if (!taken(name)) return name;
        var stem = dir ? name : Path.GetFileNameWithoutExtension(name);
        var ext = dir ? "" : Path.GetExtension(name);
        if (stem.Length == 0) (stem, ext) = (name, "");
        for (int i = 1; ; i++)
            if ($"{stem} ({i}){ext}" is var n && !taken(n)) return n;
    }
}
