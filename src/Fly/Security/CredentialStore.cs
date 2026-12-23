using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Fly;

internal interface IKeyStore
{
    byte[]? Load(Guid deviceId);
    void Save(Guid deviceId, byte[] key);
    void Delete(Guid deviceId);
}

internal sealed class MemoryKeyStore : IKeyStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte[]> _keys = new();
    public byte[]? Load(Guid id) => _keys.GetValueOrDefault(id);
    public void Save(Guid id, byte[] key) => _keys[id] = key;
    public void Delete(Guid id) => _keys.TryRemove(id, out _);
}

/// <summary>Pairing keys in Windows Credential Manager.</summary>
internal sealed class CredentialStore(string profile) : IKeyStore
{
    private string Target(Guid id) => $"Fly/{profile}/{id:N}";

    /// <summary>Where version 0.1 kept the key, when the app was called FlickFile.</summary>
    private string OldTarget(Guid id) => $"FlickFile/{profile}/{id:N}";

    public byte[]? Load(Guid id)
    {
        if (Read(Target(id)) is { } key) return key;
        if (Read(OldTarget(id)) is not { } old) return null;
        Save(id, old);
        return old;
    }

    private static byte[]? Read(string target)
    {
        if (!CredRead(target, 1, 0, out var ptr))
        {
            int err = Marshal.GetLastWin32Error();
            return err == 1168 ? null : throw new Win32Exception(err);
        }
        try
        {
            var c = Marshal.PtrToStructure<CREDENTIAL>(ptr);
            if (c.CredentialBlobSize != CryptoService.KeySize) return null;
            var key = new byte[c.CredentialBlobSize];
            Marshal.Copy(c.CredentialBlob, key, 0, key.Length);
            return key;
        }
        finally { CredFree(ptr); }
    }

    public void Save(Guid id, byte[] key) => SaveAs(Target(id), key);

    internal void SaveAs(string target, byte[] key)
    {
        var blob = Marshal.AllocHGlobal(key.Length);
        try
        {
            Marshal.Copy(key, 0, blob, key.Length);
            var c = new CREDENTIAL
            {
                Type = 1, TargetName = target, CredentialBlob = blob, CredentialBlobSize = (uint)key.Length,
                Persist = 2, UserName = "Fly",
            };
            if (!CredWrite(ref c, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(blob); }
    }

    public void Delete(Guid id) { CredDelete(Target(id), 1, 0); CredDelete(OldTarget(id), 1, 0); }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags, Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr cred);
    [DllImport("advapi32", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref CREDENTIAL cred, uint flags);
    [DllImport("advapi32", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32")] private static extern void CredFree(IntPtr p);
}
