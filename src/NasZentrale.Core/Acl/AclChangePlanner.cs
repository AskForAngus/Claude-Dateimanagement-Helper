using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using NasZentrale.Core.Paths;
using NasZentrale.Core.TrueNas;

namespace NasZentrale.Core.Acl;

/// <summary>Ein Unterordner mit eigenen Rechten, die beim Weitergeben erhalten bleiben.</summary>
public sealed record CustomFolder(string Path, NfsAcl OriginalAcl, List<NfsAce> OwnAces)
{
    public bool Protected => OriginalAcl.Protected;
}

public sealed class AclScanResult
{
    public int Directories { get; set; }
    /// <summary>Anzahl Dateien, oder -1 wenn nicht gezählt (beim Prüfen werden aus Zeitgründen nur Ordner gelesen).</summary>
    public int Files { get; set; }
    public List<CustomFolder> CustomFolders { get; } = new();
    public List<string> ChildDatasets { get; } = new();
}

public enum AceChangeKind { Added, Removed, Changed }

public sealed record AceChange(AceChangeKind Kind, NfsAce? Before, NfsAce? After)
{
    public string Text
    {
        get
        {
            var ace = After ?? Before!;
            var deny = ace.Type == AceType.Deny ? " (Verweigern)" : "";
            return Kind switch
            {
                AceChangeKind.Added => $"{ace.DisplayName} erhält {AclRules.Summary(ace.Perms)}{deny} – {AclRules.ApplyToFromFlags(ace.Flags).Label()}",
                AceChangeKind.Removed => $"{ace.DisplayName} verliert {AclRules.Summary(Before!.Perms)}{deny}",
                _ => $"{ace.DisplayName}: {DescribeChange(Before!, After!)}",
            };
        }
    }

    /// <summary>Nur nennen, was sich wirklich geändert hat (Rechte und/oder Geltungsbereich).</summary>
    private static string DescribeChange(NfsAce before, NfsAce after)
    {
        var parts = new List<string>();
        if (before.Perms != after.Perms)
            parts.Add($"{AclRules.Summary(before.Perms)} → {AclRules.Summary(after.Perms)}");
        var applyBefore = AclRules.ApplyToFromFlags(before.Flags);
        var applyAfter = AclRules.ApplyToFromFlags(after.Flags);
        if (applyBefore != applyAfter)
            parts.Add($"gilt jetzt für „{applyAfter.Label()}“ (vorher „{applyBefore.Label()}“)");
        if ((before.Flags & NfsFlag.NoPropagateInherit) != (after.Flags & NfsFlag.NoPropagateInherit))
            parts.Add(after.Flags.HasFlag(NfsFlag.NoPropagateInherit) ? "nur noch an direkte Unterobjekte" : "an alle Ebenen darunter");
        return parts.Count == 0 ? "unverändert" : string.Join("; ", parts);
    }
}

/// <summary>Was beim Speichern passieren wird – Grundlage für die Vorschau.</summary>
public sealed class AclChangePlan
{
    public required NfsAcl Before { get; init; }
    public required NfsAcl After { get; init; }
    public required bool IsDirectory { get; init; }
    public List<AceChange> Changes { get; } = new();
    public bool ProtectionChanged => Before.Protected != After.Protected;
    /// <summary>Müssen Unterordner/Dateien angepasst werden?</summary>
    public bool NeedsPropagation { get; init; }
    public AclScanResult? Scan { get; set; }
}

/// <summary>
/// Setzt Rechte wie der Windows-Explorer: Änderungen werden an Unterordner und Dateien weitergegeben,
/// Unterordner mit eigenen Rechten behalten diese. TrueNAS selbst kann das nicht (rekursives Setzen
/// überschreibt alles), deshalb wird vorher gescannt und danach gezielt wiederhergestellt.
/// </summary>
public sealed class AclChangePlanner
{
    private readonly IAclBackend _backend;

    public AclChangePlanner(IAclBackend backend) => _backend = backend;

    /// <summary>Wie viele Anfragen gleichzeitig an das NAS gehen (schnell, ohne es zu überlasten).</summary>
    public int Parallelism { get; set; } = 16;

    public static AclChangePlan CreatePlan(NfsAcl before, NfsAcl after, bool isDirectory)
    {
        var plan = new AclChangePlan
        {
            Before = before,
            After = after,
            IsDirectory = isDirectory,
            NeedsPropagation = isDirectory && !AclRules.SameInheritance(before.Aces, after.Aces),
        };

        var oldList = before.ExplicitAces.ToList();
        var newList = after.ExplicitAces.ToList();
        if (before.Protected != after.Protected)
        {
            // Beim (De-)Aktivieren der Vererbung werden geerbte Einträge zu eigenen oder umgekehrt – nicht als Änderung zählen.
            oldList = before.Aces.ToList();
            newList = after.Aces.ToList();
        }

        foreach (var n in newList)
        {
            var match = oldList.FirstOrDefault(o => o.SamePrincipal(n) && o.Type == n.Type);
            if (match == null) plan.Changes.Add(new AceChange(AceChangeKind.Added, null, n));
            else
            {
                oldList.Remove(match);
                if (match.Perms != n.Perms || (match.Flags & ~NfsFlag.Inherited) != (n.Flags & ~NfsFlag.Inherited))
                    plan.Changes.Add(new AceChange(AceChangeKind.Changed, match, n));
            }
        }
        plan.Changes.AddRange(oldList.Select(o => new AceChange(AceChangeKind.Removed, o, null)));
        return plan;
    }

    /// <summary>
    /// Liest alle Unterordner ein und merkt sich die mit eigenen Rechten.
    /// Alle Ordner werden gleichzeitig abgearbeitet (begrenzt durch <see cref="Parallelism"/>);
    /// Dateien werden dabei nicht übertragen, nur Ordner.
    /// </summary>
    public async Task<AclScanResult> ScanAsync(NfsAcl rootAcl, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var result = new AclScanResult { Files = -1 };
        var directories = 0;
        var customs = new ConcurrentBag<CustomFolder>();
        var childDatasets = new ConcurrentBag<string>();
        using var gate = new SemaphoreSlim(Parallelism);

        async Task<T> Limited<T>(Func<Task<T>> call)
        {
            await gate.WaitAsync(ct);
            try { return await call(); }
            finally { gate.Release(); }
        }

        async Task VisitAsync(string path, NfsAcl acl)
        {
            var entries = await Limited(() => _backend.ListDirAsync(path, ct, directoriesOnly: true));
            var expectedForDirs = AclRules.InheritedFor(acl.Aces, true);
            var children = new List<Task>();
            foreach (var e in entries)
            {
                if (!e.IsDirectory || e.IsSymlink) continue;
                if (e.IsMountpoint)
                {
                    childDatasets.Add(e.Path);
                    continue;
                }
                children.Add(Task.Run(async () =>
                {
                    var childAcl = await Limited(() => _backend.GetAclAsync(e.Path, ct));
                    var n = Interlocked.Increment(ref directories);
                    if (n % 100 == 0) progress?.Report($"{n:N0} Ordner geprüft …");
                    var own = AclRules.OwnAces(childAcl, expectedForDirs);
                    if (childAcl.Protected || own.Count > 0)
                        customs.Add(new CustomFolder(e.Path, childAcl, own));
                    await VisitAsync(e.Path, childAcl);
                }, ct));
            }
            await Task.WhenAll(children);
        }

        await VisitAsync(rootAcl.Path, rootAcl);

        result.Directories = directories;
        result.ChildDatasets.AddRange(childDatasets.OrderBy(p => p, StringComparer.Ordinal));
        result.CustomFolders.AddRange(customs.OrderBy(c => NasPath.Depth(c.Path)).ThenBy(c => c.Path, StringComparer.Ordinal));
        return result;
    }

    /// <summary>
    /// Führt Aktionen Ebene für Ebene aus: innerhalb einer Ebene gleichzeitig, tiefere Ebenen erst danach
    /// (ein Ordner wird rekursiv gesetzt, bevor seine Unterordner mit eigenen Rechten wiederhergestellt werden).
    /// </summary>
    private async Task ByDepthAsync<T>(IEnumerable<T> items, Func<T, string> path, Func<T, Task> action, IProgress<string>? progress, string text, CancellationToken ct)
    {
        var list = items.ToList();
        var done = 0;
        using var gate = new SemaphoreSlim(Math.Max(1, Parallelism / 2));
        foreach (var level in list.GroupBy(x => NasPath.Depth(path(x))).OrderBy(g => g.Key))
        {
            await Task.WhenAll(level.Select(async item =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    await action(item);
                    progress?.Report($"{text} ({Interlocked.Increment(ref done)}/{list.Count}) …");
                }
                finally { gate.Release(); }
            }));
        }
    }

    /// <summary>Wendet den Plan an. Liefert die Daten zum Rückgängigmachen.</summary>
    public async Task<JsonObject> ApplyAsync(AclChangePlan plan, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var undo = new JsonObject
        {
            ["kind"] = "acl",
            ["root"] = AclJson.ToStorage(plan.Before),
            ["recursive"] = plan.NeedsPropagation,
            ["customs"] = new JsonArray(),
        };

        if (!plan.NeedsPropagation)
        {
            progress?.Report("Rechte werden gesetzt …");
            await _backend.SetAclAsync(plan.After, false, ct);
            return undo;
        }

        var scan = plan.Scan ?? await ScanAsync(plan.Before, progress, ct);
        foreach (var c in scan.CustomFolders)
            ((JsonArray)undo["customs"]!).Add(AclJson.ToStorage(c.OriginalAcl));

        progress?.Report("Rechte werden an alle Unterordner und Dateien weitergegeben …");
        await _backend.SetAclAsync(plan.After, true, ct);

        await RestoreCustomFoldersAsync(plan.After, scan.CustomFolders, progress, ct);
        return undo;
    }

    /// <summary>Setzt die eigenen Rechte der Unterordner wieder – kombiniert mit der neuen Vererbung von oben.</summary>
    private async Task RestoreCustomFoldersAsync(NfsAcl newRoot, IReadOnlyList<CustomFolder> customs, IProgress<string>? progress, CancellationToken ct)
    {
        var newAces = new Dictionary<string, List<NfsAce>>(StringComparer.Ordinal) { [NasPath.Normalize(newRoot.Path)] = newRoot.Aces };
        var rootPath = NasPath.Normalize(newRoot.Path);

        List<NfsAce> AcesAfter(string path)
        {
            path = NasPath.Normalize(path);
            if (newAces.TryGetValue(path, out var known)) return known;
            if (path == rootPath || !NasPath.IsUnder(path, rootPath)) return newRoot.Aces;
            var computed = AclRules.InheritedFor(AcesAfter(NasPath.Parent(path)), true);
            newAces[path] = computed;
            return computed;
        }

        // Neue ACLs ebenenweise vorberechnen (braucht die Ergebnisse der höheren Ebenen), dann gleichzeitig setzen.
        var prepared = new List<NfsAcl>();
        foreach (var c in customs.OrderBy(c => NasPath.Depth(c.Path)))
        {
            var acl = c.OriginalAcl.Clone();
            if (!c.Protected)
                acl.Aces = c.OwnAces.Select(a => a.Clone()).Concat(AclRules.InheritedFor(AcesAfter(NasPath.Parent(c.Path)), true)).ToList();
            newAces[NasPath.Normalize(c.Path)] = acl.Aces;
            prepared.Add(acl);
        }
        await ByDepthAsync(prepared, a => a.Path, a => _backend.SetAclAsync(a, true, ct), progress, "Eigene Rechte wiederherstellen", ct);
    }

    /// <summary>Macht eine frühere Änderung rückgängig (Daten aus <see cref="ApplyAsync"/>).</summary>
    public async Task UndoAsync(JsonObject undo, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var root = AclJson.Parse(undo["root"]!);
        var recursive = undo.Bool("recursive");
        progress?.Report("Alte Rechte werden wiederhergestellt …");
        await _backend.SetAclAsync(root, recursive, ct);
        if (!recursive) return;

        var customs = undo["customs"].Objects().Select(o => AclJson.Parse(o)).ToList();
        await ByDepthAsync(customs, a => a.Path, a => _backend.SetAclAsync(a, true, ct), progress, "Unterordner wiederherstellen", ct);
    }
}
