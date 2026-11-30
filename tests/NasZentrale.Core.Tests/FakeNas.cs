using NasZentrale.Core.Acl;
using NasZentrale.Core.Paths;
using NasZentrale.Core.TrueNas;

namespace NasZentrale.Core.Tests;

/// <summary>
/// Simuliertes NAS-Dateisystem. Rekursives Setzen verhält sich wie TrueNAS (nfs4xdr_winacl clone):
/// Alle Unterobjekte erhalten nur noch die geerbten Einträge – eigene Rechte gehen verloren.
/// </summary>
public sealed class FakeNas : IAclBackend
{
    private sealed class Node
    {
        public bool IsDir;
        public bool IsMount;
        public NfsAcl Acl = new();
    }

    private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _children = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    private void AddChild(string path)
    {
        var parent = NasPath.Parent(path);
        if (parent == path) return;
        if (!_children.TryGetValue(parent, out var list)) _children[parent] = list = new List<string>();
        if (!list.Contains(path)) list.Add(path);
    }

    private IEnumerable<string> ChildrenOf(string path) =>
        _children.TryGetValue(path, out var list) ? list.ToList() : Enumerable.Empty<string>();

    public int SetAclCalls { get; private set; }

    public FakeNas Dir(string path, NfsAcl? acl = null, bool mount = false)
    {
        _nodes[path] = new Node { IsDir = true, IsMount = mount, Acl = Prepare(path, acl ?? InheritFromParent(path, true)) };
        AddChild(path);
        return this;
    }

    public FakeNas File(string path, NfsAcl? acl = null)
    {
        _nodes[path] = new Node { IsDir = false, Acl = Prepare(path, acl ?? InheritFromParent(path, false)) };
        AddChild(path);
        return this;
    }

    private static NfsAcl Prepare(string path, NfsAcl acl)
    {
        var c = acl.Clone();
        c.Path = path;
        return c;
    }

    private NfsAcl InheritFromParent(string path, bool isDir) =>
        new() { Aces = AclRules.InheritedFor(_nodes[NasPath.Parent(path)].Acl.Aces, isDir) };

    public NfsAcl Acl(string path)
    {
        lock (_lock) return _nodes[path].Acl.Clone();
    }

    public Task<NfsAcl> GetAclAsync(string path, CancellationToken ct = default) => Task.FromResult(Acl(path));

    public Task<IReadOnlyList<FsEntry>> ListDirAsync(string path, CancellationToken ct = default, bool directoriesOnly = false)
    {
        lock (_lock)
        {
            IReadOnlyList<FsEntry> list = ChildrenOf(path)
                .Select(c => (Path: c, Node: _nodes[c]))
                .Where(x => !directoriesOnly || x.Node.IsDir)
                .Select(x => new FsEntry(NasPath.Name(x.Path), x.Path, x.Node.IsDir, false, 0, x.Node.IsMount, false, 0, 0))
                .ToList();
            return Task.FromResult(list);
        }
    }

    public Task SetAclAsync(NfsAcl acl, bool recursive, CancellationToken ct = default)
    {
        lock (_lock)
        {
            SetAclCalls++;
            _nodes[acl.Path].Acl = Prepare(acl.Path, acl);
            if (recursive) Propagate(acl.Path);
        }
        return Task.CompletedTask;
    }

    private void Propagate(string path)
    {
        foreach (var child in ChildrenOf(path))
        {
            var node = _nodes[child];
            if (node.IsMount) continue;
            node.Acl = new NfsAcl { Path = child, Aces = AclRules.InheritedFor(_nodes[path].Acl.Aces, node.IsDir) };
            if (node.IsDir) Propagate(child);
        }
    }
}
