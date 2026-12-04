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
    /// <summary>
    /// One call site. <c>Node</c> is an InvocationExpression, a BaseObjectCreationExpression, or a
    /// ConstructorInitializer (`: base(..)` / `: this(..)`); <c>Location</c> is the span the call node
    /// records (for an initializer: the `base`/`this` keyword through its argument list, without the
    /// leading colon).
    /// </summary>
    public readonly record struct Site(string Key, SyntaxNode Node, Location Location, bool IsConstructor);

    /// <summary>
    /// Walk the given scopes for call expressions in source order, yielding each with the body-local
    /// key it is (or will be) recorded under. The key derivation is identical for L1 and L2 because
    /// both call this method.
    /// </summary>
    public static IEnumerable<Site> Walk(IEnumerable<SyntaxNode> scopes, SemanticModel model)
    {
        var seenAtPos = new Dictionary<string, int>();
        foreach (var scope in scopes)
        foreach (var node in scope.DescendantNodesAndSelf())
        {
            Location location;
            bool isCtor;
            switch (node)
            {
                // nameof(x) parses as an invocation but is a compile-time constant, not a call.
                case InvocationExpressionSyntax inv when IsNameOf(inv, model): continue;
                case InvocationExpressionSyntax inv: location = inv.GetLocation(); isCtor = false; break;
                // Both explicit `new T(...)` and implicit `new(...)` creations.
                case BaseObjectCreationExpressionSyntax obj: location = obj.GetLocation(); isCtor = true; break;
                // `: base(..)` / `: this(..)` — a chained constructor call (D-L2-constructor-calls).
                case ConstructorInitializerSyntax init:
                    location = Location.Create(init.SyntaxTree, Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(
                        init.ThisOrBaseKeyword.SpanStart, init.ArgumentList.Span.End));
                    isCtor = true;
                    break;
                // `class D(int x) : B(x)` — the primary constructor's base call (spec §4.9, decision 19).
                case PrimaryConstructorBaseTypeSyntax pb:
                    location = Location.Create(pb.SyntaxTree, Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(
                        pb.Type.SpanStart, pb.ArgumentList.Span.End));
                    isCtor = true;
                    break;
                default: continue;
            }

            var loc = location.GetLineSpan().StartLinePosition;
            string baseKey = CanId.BodyLocal(loc.Line + 1, loc.Character + 1);
            string key = baseKey;
            if (seenAtPos.TryGetValue(baseKey, out int k))
            {
                k++; seenAtPos[baseKey] = k; key = $"{baseKey}/{k}";
            }
            else seenAtPos[baseKey] = 0;

            yield return new Site(key, node, location, isCtor);
        }
    }

    /// <summary>
    /// `nameof(..)` — the contextual keyword, not a user method that happens to be named nameof
    /// (then the invocation binds to that method). The compiler folds a real nameof to a constant.
    /// </summary>
    private static bool IsNameOf(InvocationExpressionSyntax inv, SemanticModel model) =>
        inv.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" }
        && model.GetSymbolInfo(inv).Symbol is null
        && model.GetConstantValue(inv) is { HasValue: true, Value: string };
}
