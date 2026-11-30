using NasZentrale.Core.Acl;

namespace NasZentrale.Services;

/// <summary>Ermittelt, welche Unterordner eigene Rechte haben (Schild-Symbol) – gleichzeitig und mit Zwischenspeicher.</summary>
public static class OwnRights
{
    public static async Task MarkAsync(string parentPath, IReadOnlyList<(string Path, Action<bool> Set)> folders, Func<bool> stillCurrent)
    {
        if (folders.Count == 0) return;
        try
        {
            var nas = Session.Current.Nas;
            var parent = await nas.GetAclCachedAsync(parentPath);
            var expected = AclRules.InheritedFor(parent.Aces, true);
            using var gate = new SemaphoreSlim(8);
            await Task.WhenAll(folders.Select(async f =>
            {
                await gate.WaitAsync();
                try
                {
                    if (!stillCurrent()) return;
                    var acl = await nas.GetAclCachedAsync(f.Path);
                    var own = acl.IsNfs4 && (acl.Protected || AclRules.OwnAces(acl, expected).Count > 0);
                    if (stillCurrent()) f.Set(own);
                }
                catch (Exception) { /* nur Markierung */ }
                finally { gate.Release(); }
            }));
        }
        catch (Exception) { /* nur Markierung */ }
    }
}
