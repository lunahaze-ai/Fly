using System.Net;

namespace Fly.Tests;

internal sealed class FakeHost : IHost
{
    public List<string> Calls { get; } = [];
    private void Log([System.Runtime.CompilerServices.CallerMemberName] string? n = null) => Calls.Add(n!);
    public void HideWindow() => Log(); public void Send(IReadOnlyList<string> p) => Calls.Add("Send " + string.Join(",", p));
    public void Cancel(Guid t) => Log(); public void Pair(IPEndPoint a) => Calls.Add($"Pair {a}"); public void RemovePeer() => Log();
    public void AllowFirewall() => Log(); public void SkipFirewall() => Log(); public void SendPending() => Log(); public void DismissPending() => Log();
    public void OpenReceiveFolder() => Log(); public void PickReceiveFolder() => Log();
    public void ConfigChanged() => Log(); public void Restart() => Log(); public void ChangeGuard() => Log(); public void SkipAccess() => Log(); public void SkipShare() => Log(); public void UpdateNow() => Log();
}
