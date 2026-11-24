using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Cansharp.Ids;
using Cansharp.Loading;
using Cansharp.Schema;

namespace Cansharp.SemanticAnalysis.CallGraph;

/// <summary>
/// L2 call-graph builder. A pure overlay over the L1 tree (keystone: L2 grows no depth):
///   1. backfill `callee` on each L1 `call` node (null → id) — the one sanctioned refinement,
///   2. emit the application-scope `call_graph` edge list,
///   3. record library/BCL callees in `external_symbols` (D-L2-external).
///
/// Mirrors codeanalyzer-go's call_graph builder: re-walk the SAME SemanticModels that built the
/// symbol table, re-derive each call site under the IDENTICAL keying L1 used (CallSiteKeyer), and
/// resolve via SymbolInfo. Because every id — caller, internal callee, @external callee — is minted
/// through the one CanId builder, a call_graph join is a byte match, never a fuzzy lookup.
///
/// Decisions (see .claude/SCHEMA_DECISIONS.md, spec docs/design/specs/v2-l2-call-graph.md):
///   D-L2-dispatch  static binding to the declared member; is_virtual marks nominal resolution.
///   D-L2-extmethods extension method → its static target (reduced symbol).
///   D-L2-indirect  delegate/event/lambda-value → callee null + is_dynamic, no edge.
///   D-L2-prov      edges carry prov ["roslyn"].
///   D-L2-weight    one edge per (src,dst); weight = number of call sites.
/// Never crashes on an unresolved site — leaves callee null, skips the edge (honest gap).
/// </summary>
public sealed class CallGraphBuilder(CanId canId)
{
    private const string Prov = "roslyn";

    public sealed record Result(
        Dictionary<string, Module> SymbolTable,
        List<CallGraphEdge> Edges,
        Dictionary<string, ExternalSymbol> Externals);

    /// <summary>
    /// Resolve every call site in <paramref name="symbolTable"/> against the compilation's semantic
    /// models, returning a new symbol table (callee backfilled), the edge list, and external symbols.
    /// The input tree is not mutated — records are rebuilt.
    /// </summary>
    public Result Build(Dictionary<string, Module> symbolTable, CompilationBuilder.Built built)
    {
        // Set of all in-project callable ids — separates internal callees (get an edge) from
        // library callees (recorded in externals, still get an edge to the @external id).
        var knownIds = CollectCallableIds(symbolTable);

        var externals = new Dictionary<string, ExternalSymbol>();
        // (src,dst) → accumulated weight, with first-seen order preserved for determinism.
        var edgeWeight = new Dictionary<(string src, string dst), int>();
        var edgeOrder = new List<(string src, string dst)>();

        // Process files in sorted key order so externals' first-writer content and the edge list
        // never depend on dictionary iteration order (determinism, Go precedent).
        var newTable = new Dictionary<string, Module>(symbolTable.Count);
        foreach (var fileKey in symbolTable.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var module = symbolTable[fileKey];
            if (!built.ModelByFileKey.TryGetValue(fileKey, out var model))
            {
                newTable[fileKey] = module; // no model (shouldn't happen) → leave L1 as-is
                continue;
            }

            var resolver = new CallResolver(canId, model, knownIds, externals, Record);
            newTable[fileKey] = resolver.ResolveModule(module);
        }

        // Materialize edges in first-seen order.
        var edges = edgeOrder
            .Select(k => new CallGraphEdge
            {
                Src = k.src,
                Dst = k.dst,
                Prov = new List<string> { Prov },
                Weight = edgeWeight[k],
            })
            .ToList();

        return new Result(newTable, edges, externals);

        // local: accumulate one edge per (src,dst) pair (D-L2-weight).
        void Record(string src, string dst)
        {
            var key = (src, dst);
            if (edgeWeight.TryGetValue(key, out int w)) edgeWeight[key] = w + 1;
            else { edgeWeight[key] = 1; edgeOrder.Add(key); }
        }
    }

    private static HashSet<string> CollectCallableIds(Dictionary<string, Module> table)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in table.Values)
        {
            foreach (var fn in module.Functions.Values) ids.Add(fn.Id);
            foreach (var type in module.Types.Values) AddTypeCallables(type, ids);
        }
        return ids;
    }

    private static void AddTypeCallables(TypeNode type, HashSet<string> ids)
    {
        if (type.Callables is not null)
            foreach (var c in type.Callables.Values) ids.Add(c.Id);
    }
}
