using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cansharp.Loading;

/// <summary>
/// Builds one CSharpCompilation per project (spec §4.3 / D2 — no MSBuild). Each project's
/// references come from its project.assets.json (AssetsReader): NuGet package dlls + the
/// framework reference pack. &lt;ProjectReference&gt;s are wired as CompilationReferences in
/// dependency order so a downstream project sees upstream symbols.
///
/// Graceful degradation (§4.3 failure mode): a project with no assets file falls back to the
/// host runtime's trusted-platform-assemblies, so analysis still runs (lower fidelity) rather
/// than failing.
/// </summary>
public sealed class CompilationBuilder
{
    public readonly record struct ParsedFile(SourceFile Source, SyntaxTree Tree, string Text, string AssemblyName);

    public sealed record Built(IReadOnlyList<ParsedFile> Files,
                               IReadOnlyDictionary<string, SemanticModel> ModelByFileKey);

    private readonly AssetsReader _assets = new();

    public Built Build(ProjectLoader.Loaded loaded)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);

        // Parse every file once; keep trees grouped per project.
        var treesByProject = new Dictionary<string, List<(ParsedFile pf, SyntaxTree tree)>>();
        var allParsed = new List<ParsedFile>();

        void ParseInto(string asmName, IEnumerable<SourceFile> files, string key)
        {
            var list = treesByProject.TryGetValue(key, out var ex) ? ex : (treesByProject[key] = new());
            foreach (var src in files)
            {
                var text = File.ReadAllText(src.AbsolutePath);
                var tree = CSharpSyntaxTree.ParseText(text, parseOptions, path: src.FileKey);
                var pf = new ParsedFile(src, tree, text, asmName);
                list.Add((pf, tree));
                allParsed.Add(pf);
            }
        }

        foreach (var proj in loaded.Projects)
        {
            ParseInto(proj.AssemblyName, proj.Files, proj.CsprojAbsPath);

            // <ImplicitUsings>enable>: the SDK injects a set of `global using`s via a build-generated
            // GlobalUsings.g.cs the analyzer never parses (obj/ is skipped, and a restore-only tree
            // has no build output). Synthesize the equivalent tree so implicit namespaces (System,
            // System.Threading.Tasks, and for Web/Worker SDKs the ASP.NET/Hosting set) bind — without
            // it, Task/Guid/DateTime/etc. are unbound (CS0246) and calls through them stay unresolved.
            if (proj.ImplicitUsings)
            {
                var src = ImplicitUsingsSource(proj.Sdk);
                if (src.Length > 0)
                {
                    var tree = CSharpSyntaxTree.ParseText(src, parseOptions,
                        path: proj.CsprojAbsPath + "/__ImplicitUsings.g.cs");
                    treesByProject[proj.CsprojAbsPath].Add((default, tree));
                }
            }
        }
        if (loaded.Orphans.Count > 0)
            ParseInto("(orphans)", loaded.Orphans, "(orphans)");

        // Build compilations per project, two-pass so ProjectReferences can be wired.
        var compilationByKey = new Dictionary<string, CSharpCompilation>();

        CSharpCompilation BaseCompilation(string asmName, List<(ParsedFile pf, SyntaxTree tree)> trees,
                                           IEnumerable<MetadataReference> refs) =>
            CSharpCompilation.Create(asmName, trees.Select(t => t.tree),
                refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        // Pass 1: each project with its own metadata refs (no project-refs yet).
        foreach (var proj in loaded.Projects)
        {
            var refs = ResolveMetadataRefs(proj.CsprojAbsPath);
            compilationByKey[proj.CsprojAbsPath] =
                BaseCompilation(proj.AssemblyName, treesByProject[proj.CsprojAbsPath], refs);
        }
        if (treesByProject.ContainsKey("(orphans)"))
            compilationByKey["(orphans)"] =
                BaseCompilation("(orphans)", treesByProject["(orphans)"], HostTpaRefs());

        // Pass 2: add CompilationReferences for <ProjectReference> (dependency edges).
        foreach (var proj in loaded.Projects)
        {
            var refs = new List<MetadataReference>();
            foreach (var depPath in proj.ProjectReferenceCsprojPaths)
                if (compilationByKey.TryGetValue(depPath, out var depComp))
                    refs.Add(depComp.ToMetadataReference());
            if (refs.Count > 0)
                compilationByKey[proj.CsprojAbsPath] =
                    compilationByKey[proj.CsprojAbsPath].AddReferences(refs);
        }

        // Map each file key to its compilation's SemanticModel. The synthesized implicit-usings tree
        // (ParsedFile.Source == null) is part of the compilation but has no file key — skip it.
        var modelByFileKey = new Dictionary<string, SemanticModel>();
        foreach (var (key, trees) in treesByProject)
        {
            var comp = compilationByKey[key];
            foreach (var (pf, tree) in trees)
                if (pf.Source.FileKey is not null)
                    modelByFileKey[pf.Source.FileKey] = comp.GetSemanticModel(tree);
        }

        return new Built(allParsed, modelByFileKey);
    }

    // The default implicit `global using` namespaces the .NET SDK injects for <ImplicitUsings>enable>,
    // by SDK kind (verified against a real `dotnet build`'s generated GlobalUsings.g.cs):
    //   base (Microsoft.NET.Sdk)      → System + the 6 common namespaces
    //   Web  (Microsoft.NET.Sdk.Web)  → base + System.Net.Http.Json + ASP.NET Core + Extensions.*
    //   Worker (Microsoft.NET.Sdk.Worker) → base + the Extensions hosting set
    private static readonly string[] BaseUsings =
    {
        "System", "System.Collections.Generic", "System.IO", "System.Linq",
        "System.Net.Http", "System.Threading", "System.Threading.Tasks",
    };
    private static readonly string[] WebExtraUsings =
    {
        "System.Net.Http.Json", "Microsoft.AspNetCore.Builder", "Microsoft.AspNetCore.Hosting",
        "Microsoft.AspNetCore.Http", "Microsoft.AspNetCore.Routing",
        "Microsoft.Extensions.Configuration", "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.Hosting", "Microsoft.Extensions.Logging",
    };
    private static readonly string[] WorkerExtraUsings =
    {
        "Microsoft.Extensions.Configuration", "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.Hosting", "Microsoft.Extensions.Logging",
    };

    private static string ImplicitUsingsSource(string sdk)
    {
        var usings = BaseUsings.AsEnumerable();
        if (sdk.EndsWith(".Web", StringComparison.OrdinalIgnoreCase))
            usings = usings.Concat(WebExtraUsings);
        else if (sdk.EndsWith(".Worker", StringComparison.OrdinalIgnoreCase))
            usings = usings.Concat(WorkerExtraUsings);
        return string.Concat(usings.Distinct().Select(ns => $"global using global::{ns};\n"));
    }

    private IEnumerable<MetadataReference> ResolveMetadataRefs(string csprojPath)
    {
        var resolved = _assets.TryRead(csprojPath);
        if (resolved is null)
            return HostTpaRefs();   // §4.3 graceful degrade: no restore → host BCL only

        // C1: de-duplicate by assembly identity before building references. Framework ref packs and
        // transitive NuGet dlls routinely carry the SAME assembly at different versions (e.g.
        // System.ComponentModel.Annotations 10.0.0.0 vs 6.0.0.0) — adding both makes every type in it
        // ambiguous (CS0433) and that type stops binding. Keep one dll per simple assembly name, the
        // highest version. Framework refs are listed first so, on an exact version tie, they win.
        var winners = DedupeByAssemblyIdentity(resolved.FrameworkRefDllPaths.Concat(resolved.PackageDllPaths));

        var refs = new List<MetadataReference>();
        foreach (var dll in winners)
            TryAdd(refs, dll);

        // If assets produced nothing usable, still fall back so the project can parse+bind BCL.
        if (refs.Count == 0)
            return HostTpaRefs();
        return refs;
    }

    /// <summary>
    /// Keep one dll per simple assembly name — the highest <see cref="Version"/>. Order of the input
    /// is the tie-break (first wins on an equal version), so callers list the preferred source first.
    /// A dll whose identity can't be read is kept under its file name (never silently dropped).
    /// </summary>
    internal static IReadOnlyList<string> DedupeByAssemblyIdentity(IEnumerable<string> dllPaths)
    {
        // name -> (version, path, order). Lower-cased name for case-insensitive identity.
        var best = new Dictionary<string, (System.Version ver, string path, int order)>(StringComparer.OrdinalIgnoreCase);
        int order = 0;
        foreach (var path in dllPaths)
        {
            var (name, ver) = ReadAssemblyIdentity(path);
            int ord = order++;
            if (!best.TryGetValue(name, out var cur) || ver > cur.ver)
                best[name] = (ver, path, ord);
            // equal version: keep the earlier one (framework-first ordering wins) — do nothing.
        }
        // Preserve input order among winners for deterministic output.
        return best.Values.OrderBy(w => w.order).Select(w => w.path).ToList();
    }

    /// <summary>
    /// Read (simpleName, version) from a managed dll via its metadata, WITHOUT loading it. Falls back
    /// to (fileName, 0.0) when the file can't be read as a PE assembly — so it's deduped by file name.
    /// </summary>
    private static (string name, System.Version ver) ReadAssemblyIdentity(string dllPath)
    {
        try
        {
            using var fs = File.OpenRead(dllPath);
            using var pe = new System.Reflection.PortableExecutable.PEReader(fs);
            var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            var def = md.GetAssemblyDefinition();
            string name = md.GetString(def.Name);
            return (name, def.Version);
        }
        catch
        {
            return (Path.GetFileNameWithoutExtension(dllPath), new System.Version(0, 0));
        }
    }

    private static void TryAdd(List<MetadataReference> refs, string dllPath)
    {
        try { refs.Add(MetadataReference.CreateFromFile(dllPath)); } catch { /* skip unreadable */ }
    }

    private static IEnumerable<MetadataReference> HostTpaRefs()
    {
        var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        if (string.IsNullOrEmpty(tpa)) yield break;
        var sep = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (var path in tpa.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            MetadataReference? r = null;
            try { r = MetadataReference.CreateFromFile(path); } catch { }
            if (r is not null) yield return r;
        }
    }
}
