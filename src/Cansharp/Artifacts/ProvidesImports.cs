using System.Text.Json;
using Cansharp.Loading;
using Cansharp.Schema;

namespace Cansharp.Artifacts;

/// <summary>
/// Artifacts spec decision 11: a NuGet dependency's `provides_imports` are the namespaces Roslyn bound
/// from that package's compile assemblies (L2+). Package → assemblies comes from the declaring
/// project's project.assets.json (targets[tfm]["Name/Version"].compile); assembly → namespaces from
/// the external callees the L2 resolver recorded. Packages with no restore data stay empty.
/// </summary>
public static class ProvidesImports
{
    public static List<Dependency> Fill(List<Dependency> deps, string inputRoot, string artifactPrefix,
        IReadOnlySet<(string Assembly, string Namespace)> bound)
    {
        var byAssembly = bound.GroupBy(b => b.Assembly, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Namespace).ToHashSet(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);
        var assetsCache = new Dictionary<string, Dictionary<string, HashSet<string>>>(StringComparer.Ordinal);
        var root = Path.GetFullPath(inputRoot);

        return deps.Select(d =>
        {
            if (d.Ecosystem != "nuget" || !d.DeclaredIn.StartsWith(artifactPrefix, StringComparison.Ordinal)) return d;
            var rel = d.DeclaredIn[artifactPrefix.Length..];
            if (!rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return d;
            if (!assetsCache.TryGetValue(rel, out var pkgAssemblies))
                assetsCache[rel] = pkgAssemblies = PackageAssemblies(Path.Combine(root, rel));
            if (!pkgAssemblies.TryGetValue(d.Name, out var asms)) return d;
            var ns = asms.SelectMany(a => byAssembly.TryGetValue(a, out var s) ? s : Enumerable.Empty<string>())
                         .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            return ns.Count > 0 ? d with { ProvidesImports = ns } : d;
        }).ToList();
    }

    /// <summary>package name (case-insensitive) → compile assembly simple names, from project.assets.json.</summary>
    private static Dictionary<string, HashSet<string>> PackageAssemblies(string csprojAbs)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        if (AssetsReader.LocateAssetsFile(csprojAbs) is not { } assets) return map;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(assets));
            if (!doc.RootElement.TryGetProperty("targets", out var targets)) return map;
            foreach (var tfm in targets.EnumerateObject())
                foreach (var lib in tfm.Value.EnumerateObject())
                {
                    int slash = lib.Name.IndexOf('/');
                    if (slash <= 0 || !lib.Value.TryGetProperty("compile", out var compile)) continue;
                    var set = map.TryGetValue(lib.Name[..slash], out var s) ? s : map[lib.Name[..slash]] = new(StringComparer.OrdinalIgnoreCase);
                    foreach (var f in compile.EnumerateObject())
                        if (f.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) set.Add(Path.GetFileNameWithoutExtension(f.Name));
                }
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException) { }
        return map;
    }
}
