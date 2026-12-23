namespace FlickFile;

/// <summary>The files and folders to send, listed once. Folders go as individual files with relative paths.</summary>
internal sealed class SendBatch
{
    private SendBatch(Guid id, Offer offer, List<string> sources, List<string> paths, string title) => (Id, Offer, Sources, Paths, Title) = (id, offer, sources, paths, title);

    public Guid Id { get; }
    /// <summary>What the user picked, for "Send again".</summary>
    public List<string> Paths { get; }

    public Offer Offer { get; }
    /// <summary>Full source paths, in the same order as the offer's items.</summary>
    public List<string> Sources { get; }
    public string Title { get; }

    public static SendBatch Create(BatchKind kind, IEnumerable<string> paths, CancellationToken ct = default, Guid? id = null)
    {
        var picked = paths.ToList();
        var items = new List<OfferItem>();
        var sources = new List<string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tops = new List<string>();
        foreach (var raw in picked)
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            bool dir = Directory.Exists(path);
            if (!dir && !File.Exists(path)) throw new TransferException($"Not found: {raw}");
            var name = Path.GetFileName(path);
            if (name.Length == 0) name = $"Drive {path[0]}";
            name = UniqueName(name, dir, n => !used.Add(n));
            tops.Add(name);
            if (dir) AddFolder(new DirectoryInfo(path), name);
            else AddFile(new FileInfo(path), name);
        }
        if (items.Count == 0) throw new TransferException("Nothing to send.");
        var title = tops.Count == 1 ? tops[0] : $"{tops.Count} items";
        return new SendBatch(id ?? Guid.NewGuid(), new Offer(kind, items), sources, picked, title);

        void AddFile(FileInfo f, string rel)
        {
            items.Add(new OfferItem(rel, f.Length, f.LastWriteTimeUtc.Ticks, false));
            sources.Add(f.FullName);
        }

        void AddFolder(DirectoryInfo d, string rel)
        {
            ct.ThrowIfCancellationRequested();
            items.Add(new OfferItem(rel, 0, 0, true));
            sources.Add(d.FullName);
            foreach (var e in d.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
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
