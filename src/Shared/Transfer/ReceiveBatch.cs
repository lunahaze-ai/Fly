using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Fly;

/// <summary>
/// One incoming batch. Everything is written to a hidden work folder on the destination drive, verified there,
/// and only then moved into place, so the receive folder never holds a partial or corrupt file.
/// The work folder's name comes from the batch contents, so sending the same files again resumes.
/// </summary>
internal sealed class ReceiveBatch : IDisposable
{
    public const string WorkName = ".fly-partial";
    private readonly Offer _offer;
    private readonly string _work, _done;
    private readonly bool[] _complete;
    private readonly string[] _names; // as they are stored here
    private FileStream? _file;
    private IncrementalHash? _hash;
    private int _index = -1;
    private long _position;

    public ReceiveBatch(string root, Guid sender, Offer offer)
    {
        _names = SafePath.Localize(offer);
        _offer = offer;
        Key = MakeKey(sender, offer);
        var parent = Path.Combine(root, WorkName);
        Directory.CreateDirectory(parent).Attributes |= FileAttributes.Hidden;
        _work = Path.Combine(parent, Key);
        _done = Path.Combine(_work, "done");
        _complete = new bool[offer.Items.Count];
    }

    public string Key { get; }
    public long Received { get; private set; }

    public static string MakeKey(Guid sender, Offer offer)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(Encoding.UTF8.GetBytes($"{sender:N}|{offer.Kind}"));
        foreach (var i in offer.Items) h.AppendData(Encoding.UTF8.GetBytes($"\n{i.Path}|{i.Size}|{i.MTime}|{i.Dir}"));
        return Convert.ToHexString(h.GetHashAndReset(), 0, 16);
    }

    /// <summary>Prepares the work folder, checks free space and returns what is already here.</summary>
    public long[] Prepare()
    {
        Directory.CreateDirectory(_done);
        Directory.SetLastWriteTimeUtc(_work, DateTime.UtcNow);
        var offsets = new long[_offer.Items.Count];
        for (int n = 0; n < offsets.Length; n++)
        {
            var item = _offer.Items[n];
            var final = DonePath(n);
            if (item.Dir) { Directory.CreateDirectory(final); offsets[n] = -1; }
            else if (new FileInfo(final) is { Exists: true } f && f.Length == item.Size) offsets[n] = -1;
            else if (new FileInfo(PartPath(n)) is { Exists: true } p)
            {
                if (p.Length <= item.Size) offsets[n] = p.Length;
                else p.Delete();
            }
            _complete[n] = offsets[n] == -1;
            Received += _complete[n] ? item.Size : offsets[n];
        }
        long needed = _offer.TotalBytes - Received, free = FreeSpace(_work);
        if (needed > free) throw new TransferException($"Not enough disk space: {Format.Bytes(needed)} needed, {Format.Bytes(free)} free.");
        return offsets;
    }

    public void Begin(int index, long offset, CancellationToken ct)
    {
        if (_file is not null || (uint)index >= (uint)_complete.Length || _complete[index]) throw new ProtocolException("Unexpected file.");
        _index = index;
        _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        _file = new FileStream(PartPath(index), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.SequentialScan);
        if (offset != _file.Length) throw new ProtocolException("Resume position mismatch.");
        // Hash what is already on disk, so the final check covers the whole file.
        var buf = ArrayPool<byte>.Shared.Rent(SecureChannel.ChunkSize);
        try
        {
            for (int n; (n = _file.Read(buf)) > 0;) { ct.ThrowIfCancellationRequested(); _hash.AppendData(buf, 0, n); }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
        _position = offset;
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (_file is null || _position + data.Length > _offer.Items[_index].Size) throw new ProtocolException("Unexpected data.");
        _file.Write(data);
        _hash!.AppendData(data);
        _position += data.Length;
        Received += data.Length;
    }

    public void End(ReadOnlySpan<byte> sha256)
    {
        if (_file is null) throw new ProtocolException("Unexpected end of file.");
        var item = _offer.Items[_index];
        bool ok = _position == item.Size && CryptographicOperations.FixedTimeEquals(_hash!.GetHashAndReset(), sha256);
        CloseFile();
        if (!ok)
        {
            File.Delete(PartPath(_index));
            throw new TransferException($"{item.Path} didn't match its checksum. The bad copy was deleted.", retry: true);
        }
        var final = DonePath(_index);
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        MoveWithRetry(() => File.Move(PartPath(_index), final, true));
        try { File.SetLastWriteTimeUtc(final, new DateTime(item.MTime, DateTimeKind.Utc)); }
        catch (Exception e) when (e is ArgumentException or IOException) { } // a date this drive can't store is not worth failing for
        if (item.Exec && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(final, File.GetUnixFileMode(final) | UnixFileMode.UserExecute);
        _complete[_index] = true;
    }

    /// <summary>Moves the verified items into <paramref name="destination"/> under names that are free there.</summary>
    public List<string> Finish(string destination)
    {
        if (_file is not null || _complete.Contains(false)) throw new ProtocolException("The batch is incomplete.");
        Directory.CreateDirectory(destination);
        var result = new List<string>();
        foreach (var entry in new DirectoryInfo(_done).GetFileSystemInfos().OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            bool dir = entry is DirectoryInfo;
            MoveWithRetry(() =>
            {
                var target = Path.Combine(destination, SendBatch.UniqueName(entry.Name, dir, n => Path.Exists(Path.Combine(destination, n))));
                if (dir) Directory.Move(entry.FullName, target); else File.Move(entry.FullName, target, false);
                result.Add(target);
            });
        }
        try { Directory.Delete(_work, true); } catch (IOException) { } // cleaned up at a later start
        return result;
    }

    /// <summary>A virus scanner may hold a new file for a moment.</summary>
    private static void MoveWithRetry(Action move)
    {
        for (int attempt = 0; ; attempt++)
            try { move(); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 8) { Thread.Sleep(50 << Math.Min(attempt, 4)); }
    }

    private string DonePath(int n) => Path.Combine(_done, _names[n].Replace('/', Path.DirectorySeparatorChar));
    private string PartPath(int n) => Path.Combine(_work, $"{n}.partial");

    private static long FreeSpace(string path)
    {
        // On Linux any folder can be its own drive, and DriveInfo accepts a folder.
        try { return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(path)! : path).AvailableFreeSpace; }
        catch (ArgumentException) { return long.MaxValue; } // network share: the write itself will fail if it is full
    }

    /// <summary>Removes work folders that no transfer has touched for a while. Only touches Fly's own hidden folder.</summary>
    public static void CleanStale(string root, TimeSpan age)
    {
        var parent = new DirectoryInfo(Path.Combine(root, WorkName));
        if (!parent.Exists) return;
        foreach (var d in parent.EnumerateDirectories())
            if (DateTime.UtcNow - d.LastWriteTimeUtc > age)
                try { d.Delete(true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void CloseFile() { _file?.Dispose(); _file = null; _hash?.Dispose(); _hash = null; }
    public void Dispose() => CloseFile();
}
