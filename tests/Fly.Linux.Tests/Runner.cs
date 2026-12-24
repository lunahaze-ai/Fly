using System.Reflection;

namespace Fly.Tests;

/// <summary>Runs the tests whose name contains one of the arguments, or all of them, one after another.</summary>
internal static class Runner
{
    private static async Task<int> Main(string[] args)
    {
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyTests"));
        int passed = 0, failed = 0;
        foreach (var m in typeof(Runner).Assembly.GetTypes().Where(t => t.IsPublic).SelectMany(t => t.GetMethods()))
        {
            if (m.GetCustomAttribute<FactAttribute>() is null) continue;
            var name = $"{m.DeclaringType!.Name}.{m.Name}";
            if (args.Length > 0 && !args.Any(name.Contains)) continue;
            var cases = m.GetCustomAttributes<InlineDataAttribute>().SelectMany(d => d.GetData(m)).DefaultIfEmpty(null);
            foreach (var c in cases)
            {
                var test = Activator.CreateInstance(m.DeclaringType);
                try
                {
                    if (m.Invoke(test, c) is Task t) await t.WaitAsync(TimeSpan.FromSeconds(50));
                    passed++;
                }
                catch (Exception e)
                {
                    failed++;
                    Console.WriteLine($"FAILED {name}({string.Join(", ", c ?? [])})\n{(e is TargetInvocationException { InnerException: { } i } ? i : e)}");
                }
                finally { (test as IDisposable)?.Dispose(); }
            }
        }
        Console.WriteLine($"{passed} passed, {failed} failed");
        return failed == 0 && passed > 0 ? 0 : 1;
    }
}
