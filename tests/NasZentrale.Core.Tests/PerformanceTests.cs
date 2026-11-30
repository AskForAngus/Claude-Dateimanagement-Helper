using System.Collections.Concurrent;
using System.Diagnostics;
using NasZentrale.Core.Acl;
using NasZentrale.Core.TrueNas;
using Xunit;
using Xunit.Abstractions;

namespace NasZentrale.Core.Tests;

/// <summary>Simuliert Netzwerk-/Server-Verzögerung pro Aufruf und zählt die Aufrufe.</summary>
public sealed class SlowNas : IAclBackend
{
    private readonly FakeNas _inner;
    private readonly int _delayMs;
    public ConcurrentDictionary<string, int> Calls { get; } = new();
    public int MaxParallel;
    private int _running;

    public SlowNas(FakeNas inner, int delayMs) { _inner = inner; _delayMs = delayMs; }

    private async Task<T> Run<T>(string name, Func<Task<T>> f)
    {
        Calls.AddOrUpdate(name, 1, (_, v) => v + 1);
        var now = Interlocked.Increment(ref _running);
        int seen;
        while ((seen = MaxParallel) < now && Interlocked.CompareExchange(ref MaxParallel, now, seen) != seen) { }
        try { await Task.Delay(_delayMs); return await f(); }
        finally { Interlocked.Decrement(ref _running); }
    }

    public Task<NfsAcl> GetAclAsync(string path, CancellationToken ct = default) => Run("getacl", () => _inner.GetAclAsync(path, ct));
    public Task SetAclAsync(NfsAcl acl, bool recursive, CancellationToken ct = default) =>
        Run("setacl", async () => { await _inner.SetAclAsync(acl, recursive, ct); return 0; });
    public Task<IReadOnlyList<FsEntry>> ListDirAsync(string path, CancellationToken ct = default, bool directoriesOnly = false) =>
        Run("listdir", () => _inner.ListDirAsync(path, ct, directoriesOnly));
}

public class PerformanceTests
{
    private readonly ITestOutputHelper _out;
    public PerformanceTests(ITestOutputHelper output) => _out = output;

    /// <summary>
    /// Typische Struktur: 6 Abteilungen × 50 Ordner × 3 Unterordner (= 1206 Ordner) mit je 10 Dateien,
    /// 20 Ordner mit eigenen Rechten. 10 ms pro Aufruf.
    /// </summary>
    internal static FakeNas BigTree()
    {
        const NfsFlag inherit = NfsFlag.FileInherit | NfsFlag.DirectoryInherit;
        var nas = new FakeNas().Dir("/d", new NfsAcl { Aces = { new NfsAce { Tag = AceTag.Owner, Perms = NfsPerm.FullControl, Flags = inherit } } });
        var custom = 0;
        for (var a = 0; a < 6; a++)
        {
            nas.Dir($"/d/a{a}");
            for (var b = 0; b < 50; b++)
            {
                var p = $"/d/a{a}/b{b}";
                if (b % 15 == 0 && custom < 20)
                {
                    custom++;
                    var acl = new NfsAcl { Aces = { new NfsAce { Tag = AceTag.Group, Id = 100 + custom, Who = "g", Perms = NfsPerm.Modify, Flags = inherit } } };
                    acl.Aces.AddRange(AclRules.InheritedFor(nas.Acl($"/d/a{a}").Aces, true));
                    nas.Dir(p, acl);
                }
                else nas.Dir(p);
                for (var c = 0; c < 3; c++)
                {
                    nas.Dir($"{p}/c{c}");
                    for (var f = 0; f < 10; f++) nas.File($"{p}/c{c}/f{f}.docx");
                }
            }
        }
        return nas;
    }

    [Fact]
    public async Task Scan_and_apply_are_fast_on_a_big_tree()
    {
        var nas = BigTree();
        var slow = new SlowNas(nas, 10);
        var planner = new AclChangePlanner(slow);
        var root = await slow.GetAclAsync("/d");

        var sw = Stopwatch.StartNew();
        var scan = await planner.ScanAsync(root);
        var scanTime = sw.Elapsed;

        var after = root.Clone();
        after.Aces.Add(new NfsAce { Tag = AceTag.Group, Id = 999, Perms = NfsPerm.Read, Flags = NfsFlag.FileInherit | NfsFlag.DirectoryInherit });
        var plan = AclChangePlanner.CreatePlan(root, after, true);
        plan.Scan = scan;
        sw.Restart();
        await planner.ApplyAsync(plan);
        var applyTime = sw.Elapsed;

        _out.WriteLine($"Ordner: {scan.Directories}, eigene Rechte: {scan.CustomFolders.Count}");
        _out.WriteLine($"Scan: {scanTime.TotalSeconds:F2}s, Anwenden: {applyTime.TotalSeconds:F2}s, max. parallel: {slow.MaxParallel}");
        _out.WriteLine("Aufrufe: " + string.Join(", ", slow.Calls.Select(kv => $"{kv.Key}={kv.Value}")));
        Assert.Equal(1206, scan.Directories);
        Assert.Equal(20, scan.CustomFolders.Count);
        Assert.Equal(-1, scan.Files); // Dateien werden beim Prüfen nicht übertragen
        Assert.True(slow.MaxParallel > 8, "Abfragen sollen gleichzeitig laufen");

        // Trotz paralleler Wiederherstellung: eigene Rechte erhalten, neue Gruppe überall angekommen.
        foreach (var c in scan.CustomFolders)
        {
            var acl = nas.Acl(c.Path);
            Assert.Contains(acl.Aces, a => a.Id == c.OwnAces[0].Id && !a.IsInherited);
            Assert.Contains(acl.Aces, a => a.Id == 999 && a.IsInherited);
        }
        Assert.Contains(nas.Acl("/d/a5/b49/c2/f9.docx").Aces, a => a.Id == 999);
    }
}
