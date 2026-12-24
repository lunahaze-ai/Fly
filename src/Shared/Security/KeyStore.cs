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
