using System.Text.RegularExpressions;

namespace Cansharp.Loading;

/// <summary>
/// Discovers C# projects and source files under an input root and computes stable,
/// repo-relative POSIX file keys (the symbol_table keys). No MSBuild (spec D2/§4.3): each
/// project's references come from its obj/project.assets.json (AssetsReader). Source files are
/// assigned to the nearest enclosing .csproj so each can be compiled with its own references.
/// </summary>
public sealed partial class ProjectLoader(string inputRoot, bool skipTests)
{
    private static readonly string[] SkipDirs = { "bin", "obj", "node_modules", ".git", ".vs" };

    public sealed record Project(string CsprojAbsPath, string AssemblyName, List<SourceFile> Files)
    {
        public List<string> ProjectReferenceCsprojPaths { get; } = new();

        /// <summary>Whether &lt;ImplicitUsings&gt; is enabled (csproj or inherited Directory.Build.props).</summary>
        public bool ImplicitUsings { get; set; }

        /// <summary>The project SDK attribute (e.g. "Microsoft.NET.Sdk", "Microsoft.NET.Sdk.Web").</summary>
        public string Sdk { get; set; } = "Microsoft.NET.Sdk";
    }

    public sealed record Loaded(string Root, IReadOnlyList<Project> Projects, IReadOnlyList<SourceFile> Orphans);

    public Loaded Load()
    {
        var root = Path.GetFullPath(inputRoot);

        // 1. discover projects
        var csprojs = Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories)
            .Where(p => !IsUnderSkipDir(Path.GetRelativePath(root, p).Replace('\\', '/')))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        var projects = csprojs.Select(p => new Project(
            CsprojAbsPath: p,
            AssemblyName: Path.GetFileNameWithoutExtension(p),
            Files: new List<SourceFile>())).ToList();

        // longest project-dir prefix wins when assigning a source file to a project
        var byDir = projects
            .Select(p => (dir: Path.GetDirectoryName(p.CsprojAbsPath)! + Path.DirectorySeparatorChar, proj: p))
            .OrderByDescending(x => x.dir.Length)
            .ToList();

        // 2. discover sources, assign to owning project (or orphan)
        var orphans = new List<SourceFile>();
        foreach (var abs in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, abs).Replace('\\', '/');
            if (ShouldSkip(rel)) continue;
            var sf = new SourceFile(abs, rel);
            var owner = byDir.FirstOrDefault(x => abs.StartsWith(x.dir, StringComparison.Ordinal)).proj;
            if (owner is not null) owner.Files.Add(sf);
            else orphans.Add(sf);
        }

        // 3. parse <ProjectReference> + SDK/ImplicitUsings from each csproj (for CompilationBuilder)
        foreach (var proj in projects)
        {
            ReadProjectReferences(proj);
            ReadProjectSettings(proj, root);
        }

        foreach (var proj in projects)
            proj.Files.Sort((a, b) => string.CompareOrdinal(a.FileKey, b.FileKey));
        orphans.Sort((a, b) => string.CompareOrdinal(a.FileKey, b.FileKey));

        return new Loaded(root, projects, orphans);
    }

    private void ReadProjectReferences(Project proj)
    {
        string xml;
        try { xml = File.ReadAllText(proj.CsprojAbsPath); } catch { return; }
        var dir = Path.GetDirectoryName(proj.CsprojAbsPath)!;
        foreach (Match m in ProjectRefRegex().Matches(xml))
        {
            var relInclude = m.Groups["inc"].Value.Replace('\\', Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(Path.Combine(dir, relInclude));
            if (File.Exists(full)) proj.ProjectReferenceCsprojPaths.Add(full);
        }
    }

    /// <summary>
    /// Read the project's SDK attribute and &lt;ImplicitUsings&gt; setting. ImplicitUsings may be set
    /// on the csproj or inherited from a Directory.Build.props at any ancestor up to the input root
    /// (MSBuild import hierarchy). The csproj wins if it sets the property explicitly.
    /// </summary>
    private void ReadProjectSettings(Project proj, string root)
    {
        string xml;
        try { xml = File.ReadAllText(proj.CsprojAbsPath); } catch { return; }

        var sdkMatch = SdkAttrRegex().Match(xml);
        if (sdkMatch.Success) proj.Sdk = sdkMatch.Groups["sdk"].Value.Trim();

        // ImplicitUsings: csproj first, then walk up Directory.Build.props to the input root.
        var self = ImplicitUsingsRegex().Match(xml);
        if (self.Success) { proj.ImplicitUsings = IsEnabled(self.Groups["v"].Value); return; }

        var rootFull = Path.GetFullPath(root);
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(proj.CsprojAbsPath)!);
             dir is not null; dir = dir.Parent)
        {
            var props = Path.Combine(dir.FullName, "Directory.Build.props");
            if (File.Exists(props))
            {
                try
                {
                    var m = ImplicitUsingsRegex().Match(File.ReadAllText(props));
                    if (m.Success) { proj.ImplicitUsings = IsEnabled(m.Groups["v"].Value); return; }
                }
                catch { /* unreadable props — keep looking */ }
            }
            if (string.Equals(dir.FullName, rootFull, StringComparison.Ordinal)) break;
        }
    }

    private static bool IsEnabled(string value) =>
        value.Trim().Equals("enable", StringComparison.OrdinalIgnoreCase) ||
        value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

    private bool ShouldSkip(string relPosix)
    {
        if (IsUnderSkipDir(relPosix)) return true;
        if (skipTests)
        {
            foreach (var seg in relPosix.Split('/'))
            {
                var lower = seg.ToLowerInvariant();
                if (lower is "test" or "tests" || lower.EndsWith(".tests")) return true;
            }
        }
        return false;
    }

    private static bool IsUnderSkipDir(string relPosix)
    {
        var segs = relPosix.Split('/');
        foreach (var seg in segs[..^1])
            if (SkipDirs.Contains(seg)) return true;
        return false;
    }

    [GeneratedRegex("<ProjectReference\\s+Include\\s*=\\s*\"(?<inc>[^\"]+)\"")]
    private static partial Regex ProjectRefRegex();

    [GeneratedRegex("<Project\\b[^>]*\\bSdk\\s*=\\s*\"(?<sdk>[^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex SdkAttrRegex();

    [GeneratedRegex("<ImplicitUsings>\\s*(?<v>[^<]+?)\\s*</ImplicitUsings>", RegexOptions.IgnoreCase)]
    private static partial Regex ImplicitUsingsRegex();
}

public readonly record struct SourceFile(string AbsolutePath, string FileKey);
