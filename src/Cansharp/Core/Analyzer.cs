using Cansharp.Analysis;
using Cansharp.Ids;
using Cansharp.Loading;
using Cansharp.Options;
using Cansharp.Schema;
using Cansharp.SemanticAnalysis.CallGraph;
using Cansharp.SyntacticAnalysis;

namespace Cansharp.Core;

/// <summary>
/// ORCHESTRATOR ONLY (architecture rule 1). Short, pure delegation: resolve identity →
/// discover sources → build compilation → build symbol table (L1) → run pass pipeline →
/// assemble the Analysis envelope. No per-node parsing inlined here.
/// </summary>
public sealed class Analyzer(string version)
{
    public AnalysisDocument Analyze(AnalysisOptions opts)
    {
        if (opts.Input is null)
            throw new IdentityException("input (-i) is required");

        var identity = IdentityResolver.Resolve(opts.Input, opts.Application, opts.Namespace);
        var canId = new CanId(identity.Namespace, identity.Application);

        var loaded = new ProjectLoader(opts.Input, opts.SkipTests).Load();
        var built = new CompilationBuilder().Build(loaded);

        // One FileContext per parsed file, and the one type-identity routine over all of them
        // (spec §4.7: a type's owner module is decided across files).
        var files = built.Files.Select(f => new FileContext(
            f.Source.FileKey, f.Tree, built.ModelByFileKey[f.Source.FileKey], new SpanFactory(f.Text),
            f.Text, f.AssemblyName, TypeIdentity.IsGeneratedFile(f.Source.FileKey, f.Text))).ToList();
        var typeIdentity = new TypeIdentity(canId, files);
        var builder = new SymbolTableBuilder(canId, typeIdentity);

        var symbolTable = new Dictionary<string, Module>();
        foreach (var file in files)
            symbolTable[file.FileKey] = builder.BuildModule(file);

        // Repository artifact layer (artifacts spec): parse-only, identical at every level.
        var repo = new Cansharp.Artifacts.ArtifactCollector(canId, opts.ArtifactText).Collect(opts.Input);

        var app = new Application
        {
            Id = canId.ApplicationId,
            Name = identity.Application,
            ApplicationName = identity.Application,
            IdentityNamespace = identity.Namespace,
            SymbolTable = symbolTable,
            Artifacts = repo.Artifacts.Count > 0 ? repo.Artifacts : null,
            Dependencies = repo.Dependencies.Count > 0 ? repo.Dependencies : null,
        };

        // L2 (-a 2 ⇒ -a 1): resolver call_graph + callee backfill + external_symbols. A pure
        // overlay on the L1 tree (keystone: L2 grows no depth). Implies L1.
        int level = Math.Max(1, opts.AnalysisLevel);
        if (level >= 2)
        {
            var l2 = new CallGraphBuilder(canId, typeIdentity).Build(symbolTable, builder.Scopes);
            app = app with
            {
                SymbolTable = l2.SymbolTable,
                CallGraph = l2.Edges.Count > 0 ? l2.Edges : null,
                ExternalSymbols = l2.Externals.Count > 0 ? l2.Externals : null,
                // Artifacts spec decision 11: namespaces each NuGet dependency supplied (L2+).
                Dependencies = app.Dependencies is null ? null
                    : Cansharp.Artifacts.ProvidesImports.Fill(app.Dependencies, opts.Input,
                        canId.ApplicationRoot + "/artifact/", l2.BoundNamespaces),
            };
        }

        app = PassRegistry.RunPipeline(app); // seam: no-op until finders exist

        return new AnalysisDocument
        {
            MaxLevel = level,
            Analyzer = new AnalyzerInfo { Version = version },
            Application = app,
        };
    }
}
