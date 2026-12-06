using System.Text.Json;

namespace Cansharp.Loading;

/// <summary>
/// Reads obj/project.assets.json (written by `dotnet restore`) to resolve a project's
/// metadata references without invoking MSBuild (spec D2 / §4.3). Resolves:
///   * NuGet package dlls — from targets[tfm][id/ver].compile against packageFolders (§4.3);
///   * the framework reference pack — NOT in targets (per #40's §4.3 correction); located via
///     the net8.0 *.Ref download packages in the NuGet folder, keyed off runtimeIdentifierGraphPath.
/// Project-to-project references (targets entries with type "project") are returned separately
/// so CompilationBuilder can wire them as CompilationReferences in dependency order.
/// </summary>
public sealed class AssetsReader
{
    public sealed record Resolved(
        string Tfm,
        IReadOnlyList<string> PackageDllPaths,
        IReadOnlyList<string> FrameworkRefDllPaths,
        IReadOnlyList<string> ProjectRefPaths);   // absolute .csproj paths of <ProjectReference>s

    /// <summary>Returns null (graceful degrade, §4.3 failure mode) if no assets file exists.</summary>
    public Resolved? TryRead(string csprojAbsPath)
    {
        var assetsPath = LocateAssetsFile(csprojAbsPath);
        if (assetsPath is null) return null;

        using var doc = JsonDocument.Parse(File.ReadAllText(assetsPath));
        var root = doc.RootElement;

        var packageFolders = root.TryGetProperty("packageFolders", out var pf)
            ? pf.EnumerateObject().Select(p => p.Name).ToList()
            : new List<string>();

        if (!root.TryGetProperty("targets", out var targets) || targets.EnumerateObject().MoveNext() == false)
            return new Resolved("", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

        var firstTarget = targets.EnumerateObject().First();
        string tfm = firstTarget.Name;

        var packageDlls = new List<string>();
        var projectRefs = new List<string>();

        foreach (var entry in firstTarget.Value.EnumerateObject())
        {
            // entry.Name is "Id/Version"
            var slash = entry.Name.IndexOf('/');
            if (slash < 0) continue;
            string id = entry.Name[..slash];
            string ver = entry.Name[(slash + 1)..];
            string type = entry.Value.TryGetProperty("type", out var t) ? (t.GetString() ?? "") : "";

            if (type == "project")
            {
                // Resolved later from the .csproj's own <ProjectReference> list; recorded for completeness.
                continue;
            }

            if (!entry.Value.TryGetProperty("compile", out var compile)) continue;
            foreach (var rel in compile.EnumerateObject())
            {
                // skip the "_._" placeholder (ref-only, no real dll)
                if (rel.Name.EndsWith("_._")) continue;
                foreach (var folder in packageFolders)
                {
                    var full = Path.Combine(folder, id.ToLowerInvariant(), ver,
                        rel.Name.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(full)) { packageDlls.Add(full); break; }
                }
            }
        }

        var frameworkRefs = ResolveFrameworkRefPacks(root, packageFolders, tfm);

        return new Resolved(tfm, packageDlls, frameworkRefs, projectRefs);
    }

    /// <summary>
    /// Locate a project's project.assets.json. `dotnet restore` writes it to &lt;csproj-dir&gt;/obj/
    /// by default, but the intermediate-output location is frequently redirected:
    ///   * &lt;UseArtifactsOutput&gt;true&lt;/&gt; (.NET 8+) → &lt;repo-root&gt;/artifacts/obj/&lt;Proj&gt;/;
    ///   * &lt;ArtifactsPath&gt; → &lt;that path&gt;/obj/&lt;Proj&gt;/ (e.g. STranslate's `.artifacts`);
    ///   * &lt;BaseIntermediateOutputPath&gt; → that path, wholesale (e.g. Sonarr's `_temp/obj/&lt;Proj&gt;`).
    /// Resolution order: conventional obj/, then declared ArtifactsPath/BaseIntermediateOutputPath
    /// (from the csproj + the Directory.Build.props chain), then the default artifacts/ layout, then
    /// a bounded by-name search under the repo root. Returns null if none exist (graceful degrade —
    /// the project falls back to host TPA upstream).
    /// </summary>
    internal static string? LocateAssetsFile(string csprojAbsPath)
    {
        var projDir = Path.GetDirectoryName(csprojAbsPath)!;
        string projName = Path.GetFileNameWithoutExtension(csprojAbsPath);

        var conventional = Path.Combine(projDir, "obj", "project.assets.json");
        if (File.Exists(conventional)) return conventional;

        var repoRoot = FindRepoRoot(projDir);

        // Declared custom paths from the csproj + Directory.Build.props import chain. We resolve the
        // declarative forms ($(MSBuildThisFileDirectory)-relative); anything we can't resolve falls
        // through to the by-name search below rather than being mis-evaluated.
        foreach (var candidate in DeclaredIntermediateCandidates(csprojAbsPath, projDir, projName, repoRoot))
            if (File.Exists(candidate)) return candidate;

        // Default <UseArtifactsOutput> layout: <repo-root>/artifacts/obj/<ProjectName>/.
        if (repoRoot is not null)
        {
            var artifacts = Path.Combine(repoRoot, "artifacts", "obj", projName, "project.assets.json");
            if (File.Exists(artifacts)) return artifacts;
        }

        // Bounded backstop: search for obj/<ProjectName>/project.assets.json anywhere under the repo
        // root. This catches arbitrary custom intermediate roots (Sonarr `_temp/obj`, STranslate
        // `.artifacts/obj`) without evaluating MSBuild. Bounded to this project's name so it is cheap.
        if (repoRoot is not null)
        {
            var hit = SearchByName(repoRoot, projName, projDir);
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>
    /// The repo root for asset search. A .git directory is the true repo boundary, so prefer the
    /// nearest ancestor with one (custom intermediate roots like Sonarr's `_temp/obj` sit at the
    /// repo root, ABOVE the src/ Directory.Build.props). Fall back to the OUTERMOST ancestor holding
    /// a Directory.Build.props/.Packages.props when there is no .git (a bare checkout) — so a nested
    /// props doesn't anchor the search too low.
    /// </summary>
    private static string? FindRepoRoot(string startDir)
    {
        string? outermostProps = null;
        for (var dir = new DirectoryInfo(startDir); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")))
                return dir.FullName; // true repo boundary wins
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")) ||
                File.Exists(Path.Combine(dir.FullName, "Directory.Packages.props")))
                outermostProps = dir.FullName; // keep walking; remember the highest
        }
        return outermostProps;
    }

    /// <summary>
    /// Candidate assets paths from declared &lt;ArtifactsPath&gt; / &lt;BaseIntermediateOutputPath&gt;,
    /// read from the csproj and each Directory.Build.props up to the repo root. Resolves the common
    /// declarative token $(MSBuildThisFileDirectory) (the declaring file's directory) and
    /// $(MSBuildProjectName) (the project name); other properties are left for the by-name backstop.
    /// </summary>
    private static IEnumerable<string> DeclaredIntermediateCandidates(
        string csprojAbsPath, string projDir, string projName, string? repoRoot)
    {
        // (file-to-read, that file's directory) — csproj first, then props up to the repo root.
        var sources = new List<(string file, string dir)> { (csprojAbsPath, projDir) };
        for (var dir = new DirectoryInfo(projDir); dir is not null; dir = dir.Parent)
        {
            var props = Path.Combine(dir.FullName, "Directory.Build.props");
            if (File.Exists(props)) sources.Add((props, dir.FullName));
            if (repoRoot is not null && string.Equals(dir.FullName, repoRoot, StringComparison.Ordinal)) break;
        }

        foreach (var (file, dir) in sources)
        {
            string xml;
            try { xml = File.ReadAllText(file); } catch { continue; }

            var art = Tag(xml, "ArtifactsPath");
            if (art is not null)
            {
                var resolved = ResolveMsbuildPath(art, dir, projName);
                if (resolved is not null)
                    yield return Path.Combine(resolved, "obj", projName, "project.assets.json");
            }

            var baseInt = Tag(xml, "BaseIntermediateOutputPath");
            if (baseInt is not null)
            {
                var resolved = ResolveMsbuildPath(baseInt, dir, projName);
                if (resolved is not null)
                    yield return Path.Combine(resolved, "project.assets.json");
            }
        }
    }

    private static string? Tag(string xml, string name)
    {
        var m = System.Text.RegularExpressions.Regex.Match(
            xml, $"<{name}>\\s*(?<v>[^<]+?)\\s*</{name}>",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups["v"].Value : null;
    }

    /// <summary>
    /// Resolve the declarative subset of an MSBuild path: $(MSBuildThisFileDirectory) → the
    /// declaring file's directory, $(MSBuildProjectName) → the project name, back/forward slashes
    /// normalized. Returns null if any OTHER $(...) property remains (we don't evaluate MSBuild).
    /// </summary>
    private static string? ResolveMsbuildPath(string raw, string declaringDir, string projName)
    {
        var s = raw.Trim()
            .Replace("$(MSBuildThisFileDirectory)", declaringDir + Path.DirectorySeparatorChar)
            .Replace("$(MSBuildProjectName)", projName)
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        if (s.Contains("$(")) return null; // an unresolved property — leave to the by-name backstop
        return Path.GetFullPath(s);
    }

    /// <summary>
    /// Bounded search for &lt;ProjectName&gt;/project.assets.json under any <c>obj</c> directory beneath
    /// the repo root — catches arbitrary custom intermediate roots. Skips bin/.git/node_modules/.vs
    /// (via EnumerationOptions) so a huge tree is cheap, and when several candidates match (two projects
    /// of the same name under one root) prefers the one whose path is closest to the project directory.
    /// </summary>
    private static string? SearchByName(string repoRoot, string projName, string projDir)
    {
        const string leaf = "project.assets.json";
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            IgnoreInaccessible = true,
        };
        try
        {
            var candidates = new List<string>();
            foreach (var objDir in Directory.EnumerateDirectories(repoRoot, projName, opts))
            {
                // we want .../obj/<projName>/ — the parent must be an "obj" directory
                if (!string.Equals(Path.GetFileName(Path.GetDirectoryName(objDir)), "obj",
                        StringComparison.OrdinalIgnoreCase)) continue;
                // skip noise dirs that EnumerationOptions can't exclude mid-path
                if (PathHasNoiseSegment(Path.GetRelativePath(repoRoot, objDir))) continue;
                var hit = Path.Combine(objDir, leaf);
                if (File.Exists(hit)) candidates.Add(hit);
            }
            if (candidates.Count == 0) return null;
            if (candidates.Count == 1) return candidates[0];
            // Disambiguate: shortest relative distance from the project dir wins (fewest path
            // segments between projDir and the assets dir) — the right project's own output tree.
            return candidates
                .OrderBy(h => RelativeSegmentDistance(projDir, h))
                .First();
        }
        catch { /* permission / IO — graceful degrade */ return null; }
    }

    private static bool PathHasNoiseSegment(string relPath)
    {
        foreach (var seg in relPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            if (seg is "bin" or ".git" or "node_modules" or ".vs") return true;
        return false;
    }

    private static int RelativeSegmentDistance(string fromDir, string toFile)
    {
        var rel = Path.GetRelativePath(fromDir, toFile);
        return rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length;
    }

    /// <summary>
    /// The framework pack is not in targets (#40 §4.3 correction). Two sources, in order:
    ///   1. the *.Ref download packages recorded under a framework's downloadDependencies, located
    ///      in the NuGet packageFolders (the pre-net10 shape);
    ///   2. net10+ carries the framework via project.frameworks[tfm].frameworkReferences with an
    ///      EMPTY downloadDependencies, so fall back to the SDK targeting packs under the dotnet
    ///      root (&lt;root&gt;/packs/&lt;Name&gt;.Ref/&lt;ver&gt;/ref/&lt;tfm&gt;/*.dll).
    /// Without this, a net10 project resolves zero framework dlls and the compilation has no
    /// System.Object (CS0518), collapsing callee resolution.
    /// </summary>
    private static IReadOnlyList<string> ResolveFrameworkRefPacks(
        JsonElement root, IReadOnlyList<string> packageFolders, string tfm)
    {
        var dlls = new List<string>();
        if (!root.TryGetProperty("project", out var project)
            || !project.TryGetProperty("frameworks", out var frameworks)) return dlls;

        foreach (var fw in frameworks.EnumerateObject())
        {
            if (!fw.Value.TryGetProperty("downloadDependencies", out var dd)) continue;
            foreach (var dep in dd.EnumerateArray())
            {
                string name = dep.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                string verRange = dep.TryGetProperty("version", out var v) ? (v.GetString() ?? "") : "";
                if (!name.EndsWith(".Ref")) continue;
                string ver = verRange.Trim('[', ']').Split(',')[0].Trim();

                foreach (var folder in packageFolders)
                {
                    // <root>/<name-lower>/<ver>/ref/<tfm-moniker>/*.dll
                    var baseDir = Path.Combine(folder, name.ToLowerInvariant(), ver, "ref");
                    if (!Directory.Exists(baseDir)) continue;
                    // pick the ref dir matching the project tfm (e.g. net8.0), else the first.
                    var tfmMoniker = TfmMoniker(tfm);
                    var refDir = Path.Combine(baseDir, tfmMoniker);
                    if (!Directory.Exists(refDir))
                        refDir = Directory.GetDirectories(baseDir).FirstOrDefault() ?? "";
                    if (refDir.Length > 0 && Directory.Exists(refDir))
                        dlls.AddRange(Directory.GetFiles(refDir, "*.dll"));
                }
            }
        }

        // net10+ shape: no .Ref downloadDependencies; the framework is named by frameworkReferences
        // (Microsoft.NETCore.App, Microsoft.AspNetCore.App) and its ref assemblies ship with the SDK
        // as targeting packs, not in the NuGet folder. Fall back to those when the above found none.
        if (dlls.Count == 0)
            dlls.AddRange(ResolveSdkTargetingPacks(frameworks, tfm));

        return dlls;
    }

    /// <summary>
    /// Resolve framework ref dlls from the SDK targeting packs named by each framework's
    /// frameworkReferences, under &lt;dotnet-root&gt;/packs/&lt;Name&gt;.Ref/&lt;ver&gt;/ref/&lt;tfm&gt;/.
    /// Picks the highest installed pack version for the project's TFM. This is the net10+ path.
    /// </summary>
    private static IReadOnlyList<string> ResolveSdkTargetingPacks(JsonElement frameworks, string tfm)
    {
        var dlls = new List<string>();
        var packsRoot = DotnetPacksRoot();
        if (packsRoot is null) return dlls;

        var tfmMoniker = TfmMoniker(tfm);
        foreach (var fw in frameworks.EnumerateObject())
        {
            if (!fw.Value.TryGetProperty("frameworkReferences", out var frefs)) continue;
            foreach (var fref in frefs.EnumerateObject())
            {
                // Microsoft.NETCore.App -> Microsoft.NETCore.App.Ref (the targeting pack).
                var packDir = Path.Combine(packsRoot, fref.Name + ".Ref");
                if (!Directory.Exists(packDir)) continue;

                // Highest installed version — compared as a dotted version, NOT lexically
                // (ordinal would rank "10.0.9" above "10.0.14" because '9' > '1').
                var verDir = Directory.GetDirectories(packDir)
                    .OrderBy(d => ParseVersion(Path.GetFileName(d)))
                    .LastOrDefault();
                if (verDir is null) continue;

                var refBase = Path.Combine(verDir, "ref");
                if (!Directory.Exists(refBase)) continue;
                var refDir = Path.Combine(refBase, tfmMoniker);
                if (!Directory.Exists(refDir))
                    refDir = Directory.GetDirectories(refBase).FirstOrDefault() ?? "";
                if (refDir.Length > 0 && Directory.Exists(refDir))
                    dlls.AddRange(Directory.GetFiles(refDir, "*.dll"));
            }
        }
        return dlls;
    }

    /// <summary>
    /// Locate &lt;dotnet-root&gt;/packs, trying in order: DOTNET_ROOT, then the directory of the
    /// `dotnet` executable on PATH (resolving a symlink, e.g. Homebrew's). Returns null if no
    /// packs directory can be found — the caller then degrades to host TPA upstream.
    /// </summary>
    private static string? DotnetPacksRoot()
    {
        foreach (var root in CandidateDotnetRoots())
        {
            var packs = Path.Combine(root, "packs");
            if (Directory.Exists(packs)) return packs;
        }
        return null;
    }

    private static IEnumerable<string> CandidateDotnetRoots()
    {
        var env = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(env)) yield return env;

        // The directory holding the `dotnet` executable is the dotnet root. Resolve it off PATH,
        // following a symlink so a Homebrew shim (/opt/homebrew/bin/dotnet) lands on the real SDK.
        string exe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var p in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(p, exe);
            if (!File.Exists(candidate)) continue;
            string resolved = candidate;
            try
            {
                var link = new FileInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
                if (link is not null) resolved = link.FullName;
            }
            catch { /* not a link / inaccessible — use the candidate as-is */ }
            var dir = Path.GetDirectoryName(resolved);
            if (dir is not null) yield return dir;
        }
    }

    /// <summary>
    /// Parse a pack directory version ("10.0.14", "10.0.0-preview.4.123") into a comparable Version.
    /// The prerelease suffix (after '-' or '+') is dropped; an unparseable value sorts lowest (0.0).
    /// </summary>
    internal static System.Version ParseVersion(string dirName)
    {
        int cut = dirName.IndexOfAny(new[] { '-', '+' });
        var core = cut >= 0 ? dirName[..cut] : dirName;
        return System.Version.TryParse(core, out var v) ? v : new System.Version(0, 0);
    }

    // ".NETCoreApp,Version=v8.0" or "net8.0" → "net8.0"
    private static string TfmMoniker(string tfm)
    {
        if (tfm.StartsWith("net", StringComparison.OrdinalIgnoreCase) && tfm.Contains('.') && !tfm.Contains(','))
            return tfm;
        // parse ".NETCoreApp,Version=v8.0"
        var idx = tfm.IndexOf("Version=v", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var ver = tfm[(idx + "Version=v".Length)..].TrimEnd();
            return "net" + ver;
        }
        return tfm;
    }
}
