using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Cansharp.Ids;
using Cansharp.SyntacticAnalysis;
using Cansharp.Schema;

namespace Cansharp.SemanticAnalysis.CallGraph;

/// <summary>
/// L2 call-graph builder. A pure overlay over the L1 tree (keystone: L2 grows no depth):
///   1. backfill `callee` on each L1 `call` node (null → id) — the one sanctioned refinement,
///   2. emit the application-scope `call_graph` edge list,
///   3. record library/BCL callees in `external_symbols` (D-L2-external).
///
/// Mirrors codeanalyzer-go's call_graph builder: re-walk the SAME scopes and SemanticModels L1
/// collected call sites from (the builder's scope index), under the IDENTICAL keying
/// (CallSiteKeyer), and resolve via SymbolInfo. Because every id — caller, internal callee, @external callee — is minted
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
public sealed class CallGraphBuilder(CanId canId, TypeIdentity identity)
{
    private const string Prov = "roslyn";

    public sealed record Result(
        Dictionary<string, Module> SymbolTable,
        List<CallGraphEdge> Edges,
        Dictionary<string, ExternalSymbol> Externals,
        HashSet<(string Assembly, string Namespace)> BoundNamespaces);

    /// <summary>
    /// Resolve every call site recorded at L1. <paramref name="scopes"/> is the L1 builder's
    /// callable-id → body-scope index, so each callable is re-walked over exactly the syntax (and
    /// with exactly the SemanticModel) L1 keyed its call nodes from. The input tree is not mutated.
    /// </summary>
    public Result Build(
        Dictionary<string, Module> symbolTable,
        IReadOnlyDictionary<string, SymbolTableBuilder.BodyScope> scopes)
    {
        var knownIds = CollectCallableIds(symbolTable);
        var externals = new Dictionary<string, ExternalSymbol>();
        var bound = new HashSet<(string Assembly, string Namespace)>();
        var edgeWeight = new Dictionary<(string src, string dst), int>();
        var edgeOrder = new List<(string src, string dst)>();

        // Sorted file order + recursive, ordered type/callable walk: externals' first-writer content
        // and the edge list never depend on dictionary iteration order (determinism).
        var newTable = new Dictionary<string, Module>(symbolTable.Count);
        foreach (var fileKey in symbolTable.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var module = symbolTable[fileKey];
            newTable[fileKey] = module with { Types = ResolveTypes(module.Types)! };
        }

        var edges = edgeOrder
            .Select(k => new CallGraphEdge
            {
                Src = k.src,
                Dst = k.dst,
                Prov = new List<string> { Prov },
                Weight = edgeWeight[k],
            })
            .ToList();
        return new Result(newTable, edges, externals, bound);

        Dictionary<string, TypeNode>? ResolveTypes(Dictionary<string, TypeNode>? types)
        {
            if (types is null) return null;
            var result = new Dictionary<string, TypeNode>(types.Count);
            foreach (var (key, type) in types)
            {
                Dictionary<string, Callable>? callables = null;
                if (type.Callables is not null)
                {
                    callables = new Dictionary<string, Callable>(type.Callables.Count);
                    foreach (var (sig, c) in type.Callables)
                        callables[sig] = c.Body is { Count: > 0 } && scopes.TryGetValue(c.Id, out var sc)
                            ? new CallResolver(canId, identity, sc.Model, knownIds, externals, bound, Record)
                                .ResolveCallable(c, sc.Nodes)
                            : c;
                }
                result[key] = type with { Callables = callables, Types = ResolveTypes(type.Types) };
            }
            return result;
        }

        // accumulate one edge per (src,dst) pair (D-L2-weight).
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
            Add(module.Types);
        }
        return ids;

        void Add(Dictionary<string, TypeNode>? types)
        {
            foreach (var t in (types ?? new()).Values)
            {
                foreach (var c in (t.Callables ?? new()).Values) ids.Add(c.Id);
                Add(t.Types);
            }
        }
    }
}
