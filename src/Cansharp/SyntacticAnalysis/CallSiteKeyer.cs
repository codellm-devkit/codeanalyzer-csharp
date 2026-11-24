using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Cansharp.Ids;

namespace Cansharp.SyntacticAnalysis;

/// <summary>
/// The ONE call-site enumeration + keying, shared by the L1 symbol-table builder (which records
/// the `call` body nodes) and the L2 call-graph builder (which backfills their `callee`). Keeping
/// it in one place means L1 and L2 cannot drift: a body node and its L2 resolution are keyed by the
/// identical "line:col" (with "/k" disambiguation for multiple call expressions at one position),
/// so the join is exact by construction rather than a span reverse-match.
///
/// A call site is an invocation (`f(x)`, `o.M()`) OR an object creation (`new T(...)`, implicit
/// `new()`) — D-L2-constructor-calls. Both are recorded at L1 (depth grows at L1, keystone), the
/// object-creation ones flagged is_constructor_call; L2 resolves callee/receiver on each.
/// </summary>
public static class CallSiteKeyer
{
    public readonly record struct Site(string Key, ExpressionSyntax Expression, bool IsConstructor);

    /// <summary>
    /// Walk the given scopes for call expressions in source order, yielding each with the body-local
    /// key it is (or will be) recorded under. The key derivation is identical for L1 and L2 because
    /// both call this method.
    /// </summary>
    public static IEnumerable<Site> Walk(IEnumerable<SyntaxNode> scopes)
    {
        var seenAtPos = new Dictionary<string, int>();
        foreach (var scope in scopes)
        foreach (var node in scope.DescendantNodesAndSelf())
        {
            ExpressionSyntax expr;
            bool isCtor;
            switch (node)
            {
                case InvocationExpressionSyntax inv: expr = inv; isCtor = false; break;
                // Both explicit `new T(...)` and implicit `new(...)` creations.
                case BaseObjectCreationExpressionSyntax obj: expr = obj; isCtor = true; break;
                default: continue;
            }

            var loc = expr.GetLocation().GetLineSpan().StartLinePosition;
            string baseKey = CanId.BodyLocal(loc.Line + 1, loc.Character + 1);
            string key = baseKey;
            if (seenAtPos.TryGetValue(baseKey, out int k))
            {
                k++; seenAtPos[baseKey] = k; key = $"{baseKey}/{k}";
            }
            else seenAtPos[baseKey] = 0;

            yield return new Site(key, expr, isCtor);
        }
    }
}
