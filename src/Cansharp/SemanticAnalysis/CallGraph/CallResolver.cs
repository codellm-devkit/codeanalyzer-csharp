using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Cansharp.Ids;
using Cansharp.Schema;
using Cansharp.SyntacticAnalysis;

namespace Cansharp.SemanticAnalysis.CallGraph;

/// <summary>
/// Resolves the call sites of ONE callable against the SemanticModel of the file its body lives in
/// and returns the callable with `callee` backfilled. It walks exactly the scopes L1 recorded for
/// that callable (SymbolTableBuilder.Scopes) under the same keys (CallSiteKeyer), so each
/// backfilled callee lands on the exact L1 body node. Internal callee ids come from the one
/// TypeIdentity routine L1 used, so every edge endpoint joins by construction.
/// </summary>
internal sealed class CallResolver(
    CanId canId,
    TypeIdentity identity,
    SemanticModel model,
    HashSet<string> knownIds,
    Dictionary<string, ExternalSymbol> externals,
    Action<string, string> recordEdge)
{
    /// <summary>Resolve one callable's call sites; rebuild its body with callee backfilled.</summary>
    public Callable ResolveCallable(Callable callable, List<SyntaxNode> scopes)
    {
        var newBody = new Dictionary<string, BodyNode>(callable.Body!.Count);
        // Start from the L1 body (preserves any site we don't re-encounter, unchanged).
        foreach (var (k, v) in callable.Body) newBody[k] = v;

        foreach (var site in CallSiteKeyer.Walk(scopes, model))
        {
            if (!newBody.TryGetValue(site.Key, out var node)) continue; // keyer parity guarantees hit
            newBody[site.Key] = site.IsConstructor
                ? ResolveConstructor(callable.Id, site.Node, node)
                : ResolveInvocation(callable.Id, (InvocationExpressionSyntax)site.Node, node);
        }
        return callable with { Body = newBody };
    }

    /// <summary>
    /// Resolve a single invocation to its callee id and (when resolvable) record an edge.
    /// Applies the locked L2 decisions. Never throws — an unresolved site stays callee:null.
    /// </summary>
    private BodyNode ResolveInvocation(string callerId, InvocationExpressionSyntax inv, BodyNode node)
    {
        // D-L2-indirect, checked FIRST: a call through a runtime value (delegate/event/Func<T>
        // variable) — mark is_dynamic, no callee, no edge. Roslyn resolves such a call to the
        // delegate's synthetic Invoke method, so this must precede the method-symbol branch.
        if (IsRuntimeValueTarget(inv))
            return node with { IsDynamic = true };

        var info = model.GetSymbolInfo(inv);
        if (info.Symbol is not IMethodSymbol method)
        {
            // #13: no method because C# `dynamic` defers the binding to run time (a dynamic receiver,
            // or a dynamic argument with several overloads in play) — a run-time-value call, not a
            // binding failure (D-L2-indirect). Anything else stays an honest unresolved gap.
            return IsLateBound(inv, info) ? node with { IsDynamic = true } : node;
        }

        // D-L2-callsite-context: receiver's declared type (absent for static/free calls). Captured
        // from the ORIGINAL call-site method (before extension reduction) so an extension call
        // `list.Where(..)` still anchors on `list`'s type.
        string? receiverType = ReceiverTypeOf(inv);
        bool isStatic = method.IsStatic;

        // D-L2-extmethods: an extension method called with instance syntax resolves to its static
        // target (the reduced-from method is the declared static signature).
        if (method.ReducedFrom is { } reduced) method = reduced;

        // Nominal (virtual/interface/override) binding → mark is_virtual (D-L2-dispatch).
        bool isVirtual = method.IsVirtual || method.IsAbstract || method.IsOverride
            || method.ContainingType?.TypeKind == TypeKind.Interface;

        string calleeId = CalleeId(method);
        recordEdge(callerId, calleeId);
        return node with
        {
            Callee = calleeId,
            IsVirtual = isVirtual,
            IsStaticCall = isStatic,
            ReceiverType = receiverType,
        };
    }

    /// <summary>
    /// Resolve an object-creation (`new T(...)`, implicit `new()`) or a constructor initializer
    /// (`: base(..)` / `: this(..)`, E6) to its constructor callable id and record an edge
    /// (D-L2-constructor-calls). is_constructor_call was set at L1. A creation with no resolvable
    /// constructor (e.g. an unresolved type) stays callee:null.
    /// </summary>
    private BodyNode ResolveConstructor(string callerId, SyntaxNode creation, BodyNode node)
    {
        if (model.GetSymbolInfo(creation).Symbol is not IMethodSymbol ctor)
            return node; // unresolved type / no accessible ctor — honest gap

        string calleeId = CalleeId(ctor);
        recordEdge(callerId, calleeId);
        return node with
        {
            Callee = calleeId,
            // The receiver type of a construction is the type being constructed.
            ReceiverType = ctor.ContainingType?.ToDisplayString(),
        };
    }

    /// <summary>
    /// The declared type of an instance-call's receiver, or null for a static/simple call. Handles
    /// the ordinary `recv.M()` member access plus (R3) conditional access `recv?.M()` and a
    /// parenthesized/cast receiver `(x as T).M()` / `((T)x).M()`.
    /// </summary>
    private string? ReceiverTypeOf(InvocationExpressionSyntax inv)
    {
        // recv.M(...)
        if (inv.Expression is MemberAccessExpressionSyntax member)
            return model.GetTypeInfo(member.Expression).Type?.ToDisplayString();

        // recv?.M(...) — the invocation is the WhenNotNull of a conditional access; walk up to the
        // enclosing ConditionalAccessExpression and take the type of its receiver expression.
        if (inv.Parent is MemberBindingExpressionSyntax
            or ConditionalAccessExpressionSyntax)
        {
            var cond = inv.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>();
            if (cond is not null)
                return model.GetTypeInfo(cond.Expression).Type?.ToDisplayString();
        }
        return null;
    }

    /// <summary>
    /// The callee's id: an in-project callable id when the symbol maps to one, else an @external
    /// leaf id (D-L2-external), recording the external symbol on first sight.
    /// </summary>
    private string CalleeId(IMethodSymbol method)
    {
        var origin = method.OriginalDefinition; // generic library methods → declared signature
        string sig = CanId.SignatureOf(origin);

        // Is the callee declared in the analyzed project? Its id would be an in-project callable id.
        string? inProject = TryProjectCallableId(origin, sig);
        if (inProject is not null && knownIds.Contains(inProject)) return inProject;

        // External (BCL/package) callee.
        return RecordExternal(origin, sig);
    }

    /// <summary>
    /// The in-project callable id for a method whose containing type is declared in this analysis,
    /// via the one TypeIdentity routine (owner module, namespace-qualified and nested type path) —
    /// the same composition L1 used. Null when the containing type is not in source (library).
    /// </summary>
    private string? TryProjectCallableId(IMethodSymbol method, string sig)
    {
        if (method.ContainingType is not { } containing) return null;
        // The file the member is written in (for an implicit member, its type's first declaration):
        // decides the owner when the type is a non-merging duplicate across files.
        var declRef = method.OriginalDefinition.DeclaringSyntaxReferences.FirstOrDefault()
                      ?? containing.OriginalDefinition.DeclaringSyntaxReferences.FirstOrDefault();
        string? preferFile = declRef is null ? null : identity.FileOf(declRef.SyntaxTree)?.FileKey;
        string? typeId = identity.TypeId(containing, preferFile);
        if (typeId is null) return null;

        // Accessor methods (property get/set) use the #get/#set member key, not SignatureOf.
        // Accessors use their member key, not SignatureOf: Name#get/#set, this[<params>]#get/#set
        // (§4.8), Name#add/#remove (§4.9).
        string Stem() => method.AssociatedSymbol switch
        {
            IPropertySymbol { IsIndexer: true } ix => CanId.IndexerKey(ix),
            { } assoc => assoc.Name,
            _ => method.Name,
        };
        string memberSig = method.MethodKind switch
        {
            MethodKind.PropertyGet => Stem() + "#get",
            MethodKind.PropertySet => Stem() + "#set",
            MethodKind.EventAdd => Stem() + "#add",
            MethodKind.EventRemove => Stem() + "#remove",
            _ => sig,
        };
        return canId.Member(typeId, memberSig);
    }

    private string RecordExternal(IMethodSymbol method, string sig)
    {
        // @external id: can://<ns>/<app>/@external/<containing-namespace-or-assembly>/<sig>.
        // @external is language-neutral (not csharp/), so a polyglot app shares one namespace.
        string module = method.ContainingType?.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? ns.ToDisplayString()
            : method.ContainingAssembly?.Name ?? "unknown";
        string id = $"{canId.ApplicationRoot}/@external/{CanId.Encode(module)}/{CanId.Encode(sig)}";

        if (!externals.ContainsKey(id))
        {
            externals[id] = new ExternalSymbol
            {
                Id = id,
                Name = method.Name,
                Module = module,
                Signature = sig,
                Parameters = method.Parameters.Length > 0
                    ? method.Parameters.Select((p, i) => new Parameter
                    {
                        Name = string.IsNullOrEmpty(p.Name) ? $"_{i}" : p.Name,
                        Type = p.Type.ToDisplayString(),
                        IsVariadic = p.IsParams,
                    }).ToList()
                    : null,
                ReturnType = method.MethodKind == MethodKind.Constructor || method.ReturnsVoid
                    ? null
                    : method.ReturnType.ToDisplayString(),
            };
        }
        return id;
    }

    /// <summary>
    /// The invocation is bound at run time by C# `dynamic`: Roslyn reports it as a dynamic invocation
    /// operation, or names its candidates as late-bound. Only consulted when no method was bound, so a
    /// dynamic-argument call Roslyn still binds to one method keeps its callee (#13).
    /// </summary>
    private bool IsLateBound(InvocationExpressionSyntax inv, SymbolInfo info) =>
        info.CandidateReason == CandidateReason.LateBound
        || model.GetOperation(inv) is Microsoft.CodeAnalysis.Operations.IDynamicInvocationOperation;

    /// <summary>
    /// A call through a runtime value: invoking a delegate/event instance or a local/Func&lt;T&gt;
    /// variable (D-L2-indirect). Three signals: (a) the call binds to a delegate's synthetic Invoke
    /// method; (b) the invoked expression binds to a field/local/parameter/property (a value, not a
    /// method group); (c) the invoked expression's static type is a delegate. Any one is sufficient.
    /// </summary>
    private bool IsRuntimeValueTarget(InvocationExpressionSyntax inv)
    {
        if (model.GetSymbolInfo(inv).Symbol is IMethodSymbol { MethodKind: MethodKind.DelegateInvoke })
            return true;
        var exprSymbol = model.GetSymbolInfo(inv.Expression).Symbol;
        if (exprSymbol is IFieldSymbol or ILocalSymbol or IParameterSymbol or IPropertySymbol)
            return true;
        var exprType = model.GetTypeInfo(inv.Expression).Type;
        return exprType?.TypeKind == TypeKind.Delegate;
    }
}
