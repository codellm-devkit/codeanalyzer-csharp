using System.Text.Json;
using System.Xml.Linq;
using Cansharp.Loading;
using Cansharp.Schema;

namespace Cansharp.Artifacts;

/// <summary>
/// NuGet and project dependencies (spec decisions 5–10). One record per declared
/// &lt;PackageReference&gt; (direct only, decision 6) and per &lt;ProjectReference&gt; (kind "project").
///   * spec: the Version attribute/element, else the central version from the nearest
///     Directory.Packages.props (central package management), else VersionOverride.
///   * locked_version: packages.lock.json beside the csproj (prov "lockfile"), else the restored
///     version in project.assets.json (prov "installed-metadata", decision 9).
///   * kind: build (PrivateAssets="all" / DevelopmentDependency), dev (declared in a test project),
///     else runtime (decision 10).
/// </summary>
internal sealed class DependencyExtractor(string root, Func<string, string> artifactId, IReadOnlyDictionary<string, Artifact> artifacts)
{
    public sealed record Output(List<Dependency> Dependencies, Dictionary<string, string> Extraction);

    public Output Extract()
    {
        var deps = new List<Dependency>();
        var extraction = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (rel, art) in artifacts.Where(a => a.Key.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                                                        || IsBuildProps(a.Key)))
        {
            var abs = Path.Combine(root, rel);
            var doc = TryXml(abs);
            extraction[rel] = doc is null ? "partial" : "full";
            if (doc is null) continue;

            bool isProject = rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
            bool isTest = isProject && IsTestProject(doc, Path.GetDirectoryName(abs)!);
            var central = isProject ? CentralVersions(Path.GetDirectoryName(abs)!) : new();
            var locked = isProject ? LockedVersions(abs, rel, extraction) : (new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), (string?)null);

            foreach (var pr in Elements(doc, "PackageReference"))
            {
                var name = (string?)pr.Attribute("Include");
                if (string.IsNullOrWhiteSpace(name)) continue;   // `Update=` items modify, they don't declare
                var spec = Value(pr, "Version") ?? (central.TryGetValue(name, out var cv) ? cv : null) ?? Value(pr, "VersionOverride") ?? "";
                bool build = (Value(pr, "PrivateAssets") ?? "").Split(';').Any(x => x.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
                             || string.Equals(Value(pr, "DevelopmentDependency"), "true", StringComparison.OrdinalIgnoreCase);
                var prov = new List<string> { "declared" };
                string? lockedVersion = null;
                if (locked.Item1.TryGetValue(name, out var lv)) { lockedVersion = lv; prov.Add(locked.Item2!); }
                deps.Add(new Dependency
                {
                    Name = name,
                    Ecosystem = "nuget",
                    Spec = spec,
                    Kind = build ? "build" : isTest ? "dev" : "runtime",
                    DeclaredIn = art.Id,
                    LockedVersion = lockedVersion,
                    Prov = prov,
                });
            }

            if (!isProject) continue;
            foreach (var pr in Elements(doc, "ProjectReference"))
            {
                var include = (string?)pr.Attribute("Include");
                if (string.IsNullOrWhiteSpace(include)) continue;
                var targetAbs = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(abs)!, include.Replace('\\', '/')));
                var targetRel = Path.GetRelativePath(root, targetAbs).Replace('\\', '/');
                deps.Add(new Dependency
                {
                    Name = Path.GetFileNameWithoutExtension(targetAbs),
                    Kind = "project",
                    Spec = include,
                    DeclaredIn = art.Id,
                    Target = artifacts.ContainsKey(targetRel) ? artifactId(targetRel) : null,
                });
            }
        }
        // Directory.Packages.props: a dependency manifest whose extraction is its own parse.
        foreach (var rel in artifacts.Keys.Where(k => Path.GetFileName(k).Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)))
            extraction[rel] = TryXml(Path.Combine(root, rel)) is null ? "partial" : "full";
        return new Output(deps, extraction);
    }

    // Directory.Build.props (and other .props) can declare PackageReferences for every project below.
    private static bool IsBuildProps(string rel) =>
        rel.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
        && !Path.GetFileName(rel).Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase);

    // Test-framework packages whose presence makes a project a test project.
    private static readonly string[] TestFrameworks =
    { "Microsoft.NET.Test.Sdk", "xunit", "xunit.v3", "NUnit", "MSTest", "MSTest.TestFramework", "TUnit" };

    /// <summary>
    /// A test project by the signals .NET itself uses: a test project SDK (`MSTest.Sdk`), an
    /// `IsTestProject` property in the project or an enclosing Directory.Build.props, or a
    /// test-framework package reference.
    /// </summary>
    private bool IsTestProject(XDocument doc, string projectDir)
    {
        var sdk = (string?)doc.Root?.Attribute("Sdk") ?? "";
        if (sdk.Split(';').Any(x => x.Trim().StartsWith("MSTest.Sdk", StringComparison.OrdinalIgnoreCase))) return true;
        if (IsTrue(doc, "IsTestProject")) return true;
        if (Elements(doc, "PackageReference").Any(e => TestFrameworks.Contains((string?)e.Attribute("Include") ?? "", StringComparer.OrdinalIgnoreCase)))
            return true;
        for (var dir = new DirectoryInfo(projectDir).Parent; dir is not null && dir.FullName.Length >= root.TrimEnd('/').Length; dir = dir.Parent)
        {
            var props = Path.Combine(dir.FullName, "Directory.Build.props");
            if (File.Exists(props) && TryXml(props) is { } pd && IsTrue(pd, "IsTestProject")) return true;
        }
        return false;
    }

    private static bool IsTrue(XDocument doc, string property) =>
        Elements(doc, property).Any(e => e.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>PackageVersion items of the nearest Directory.Packages.props at or above the project.</summary>
    private Dictionary<string, string> CentralVersions(string projectDir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var dir = new DirectoryInfo(projectDir); dir is not null && dir.FullName.Length >= root.TrimEnd('/').Length; dir = dir.Parent)
        {
            var props = Path.Combine(dir.FullName, "Directory.Packages.props");
            if (!File.Exists(props)) continue;
            if (TryXml(props) is { } doc)
                foreach (var pv in Elements(doc, "PackageVersion"))
                    if ((string?)pv.Attribute("Include") is { } n && Value(pv, "Version") is { } v) map[n] = v;
            break;
        }
        return map;
    }

    /// <summary>name → locked version, and the prov value it earns ("lockfile" / "installed-metadata").</summary>
    private (Dictionary<string, string>, string?) LockedVersions(string csprojAbs, string csprojRel, Dictionary<string, string> extraction)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lockRel = Path.Combine(Path.GetDirectoryName(csprojRel) ?? "", "packages.lock.json").Replace('\\', '/');
        var lockAbs = Path.Combine(root, lockRel);
        if (File.Exists(lockAbs))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(lockAbs));
                foreach (var tfm in doc.RootElement.GetProperty("dependencies").EnumerateObject())
                    foreach (var pkg in tfm.Value.EnumerateObject())
                        if (pkg.Value.TryGetProperty("resolved", out var r) && r.GetString() is { } v) map.TryAdd(pkg.Name, v);
                if (artifacts.ContainsKey(lockRel)) extraction[lockRel] = "full";
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                if (artifacts.ContainsKey(lockRel)) extraction[lockRel] = "partial";
            }
            return (map, "lockfile");
        }

        if (AssetsReader.LocateAssetsFile(csprojAbs) is { } assets)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(assets));
                foreach (var lib in doc.RootElement.GetProperty("libraries").EnumerateObject())
                {
                    int slash = lib.Name.IndexOf('/');
                    if (slash > 0) map.TryAdd(lib.Name[..slash], lib.Name[(slash + 1)..]);
                }
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
            return (map, "installed-metadata");
        }
        return (map, null);
    }

    private static XDocument? TryXml(string path)
    {
        try { return XDocument.Load(path); }
        catch (Exception e) when (e is System.Xml.XmlException or IOException) { return null; }
    }

    // MSBuild files may or may not use the 2003 namespace; match on local name.
    private static IEnumerable<XElement> Elements(XDocument doc, string localName) =>
        doc.Descendants().Where(e => e.Name.LocalName == localName);

    /// <summary>A metadata value given as an attribute or a child element.</summary>
    private static string? Value(XElement item, string name) =>
        (string?)item.Attribute(name) ?? item.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
}
