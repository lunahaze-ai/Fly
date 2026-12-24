using System.Security.Cryptography;

namespace Fly.Tests;

public class CredentialTests
{
    [Fact]
    public void CredentialManagerRoundTrip()
    {
        var s = new CredentialStore("unittest");
        var id = Guid.NewGuid();
        var key = RandomNumberGenerator.GetBytes(32);
        try { s.Save(id, key); Assert.Equal(key, s.Load(id)); }
        finally { s.Delete(id); }
        Assert.Null(s.Load(id));
    }
}
