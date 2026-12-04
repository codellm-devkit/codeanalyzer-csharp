using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Cansharp.Ids;
using Cansharp.Schema;
using Cansharp.SyntacticAnalysis;

namespace Cansharp.SemanticAnalysis.CallGraph;

/// <summary>
/// Resolves the call sites of one module against its SemanticModel and returns a rebuilt Module
/// with `callee` backfilled. Walks the same callable scopes L1 recorded (methods/constructors,
/// non-auto property accessors #get/#set, the synthesized Program/&lt;Main&gt;$) and the same
/// invocations under the same keys (CallSiteKeyer), so each backfilled callee lands on the exact
/// L1 body node and every edge endpoint joins by construction.
/// </summary>
internal sealed class CallResolver(
    CanId canId,
    SemanticModel model,
    HashSet<string> knownIds,
    Dictionary<string, ExternalSymbol> externals,
    Action<string, string> recordEdge)
{
    public Module ResolveModule(Module module)
    {
        var root = (CompilationUnitSyntax)model.SyntaxTree.GetRoot();
        string moduleId = module.Id;

        // Rebuild types with resolved callables. Functions are empty for C#, carried as-is.
        var newTypes = new Dictionary<string, TypeNode>(module.Types.Count);
        foreach (var (typeKey, type) in module.Types)
            newTypes[typeKey] = ResolveType(type, root, moduleId);

        return module with { Types = newTypes };
    }

    private TypeNode ResolveType(TypeNode type, CompilationUnitSyntax root, string moduleId)
    {
        if (type.Callables is null || type.Callables.Count == 0) return type;

        // Map each callable id back to the syntax scope(s) whose invocations L1 keyed into its body.
        var scopeByCallableId = BuildScopeIndex(type, root, moduleId);

        var newCallables = new Dictionary<string, Callable>(type.Callables.Count);
        foreach (var (sig, callable) in type.Callables)
        {
            if (callable.Body is null || callable.Body.Count == 0)
            {
                newCallables[sig] = callable;
                continue;
            }
            if (!scopeByCallableId.TryGetValue(callable.Id, out var scopes))
            {
                newCallables[sig] = callable; // no scope recovered → leave L1 body as-is
                continue;
            }
            newCallables[sig] = ResolveCallable(callable, scopes);
        }
        return type with { Callables = newCallables };
    }

    /// <summary>
    /// Reconstruct the callable-id → body-scope map for one type, mirroring SymbolTableBuilder's
    /// enumeration so keys match. Covers ordinary methods/constructors, non-auto property accessors
    /// (#get/#set, including expression-bodied getters), and the synthesized Program/&lt;Main&gt;$.
    /// </summary>
    private Dictionary<string, List<SyntaxNode>> BuildScopeIndex(
        TypeNode type, CompilationUnitSyntax root, string moduleId)
    {
        var index = new Dictionary<string, List<SyntaxNode>>(StringComparer.Ordinal);
        string typeId = type.Id;

        // Synthesized Program/<Main>$ over top-level statements (D18): its scope is the globals.
        if (type.Modifiers is not null && type.Modifiers.Contains("synthesized"))
        {
            var globals = root.Members.OfType<GlobalStatementSyntax>().Cast<SyntaxNode>().ToList();
            const string mainSig = "<Main>$(System.String[])System.Void";
            index[canId.Member(typeId, mainSig)] = globals;
            return index;
        }

        // Find the declaration syntax for this type (matched by its declared symbol's id path is
        // unnecessary — L1 keyed types by name; we match by span-enclosing declaration).
        // Match by the FULL nested path (Outer/Inner), same as L1's TypePath — so a nested type's
        // body scopes are recovered, and a partial type split across declarations in one file has
        // ALL its declarations walked (no early break).
        foreach (var decl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(decl) is not INamedTypeSymbol sym) continue;
            if (canId.Type(moduleId, TypePathWithinModule(sym)) != typeId) continue;

            foreach (var member in decl.DescendantNodes().OfType<MemberDeclarationSyntax>())
            {
                if (member.Parent != decl) continue; // only direct members of THIS declaration
                switch (member)
                {
                    case MethodDeclarationSyntax m:
                        AddMethodScope(m, typeId, index); break;
                    case ConstructorDeclarationSyntax c:
                        AddMethodScope(c, typeId, index); break;
                    // E7: mirror SymbolTableBuilder — operators, conversions, finalizers.
                    case OperatorDeclarationSyntax op:
                        AddMethodScope(op, typeId, index); break;
                    case ConversionOperatorDeclarationSyntax conv:
                        AddMethodScope(conv, typeId, index); break;
                    case DestructorDeclarationSyntax dtor:
                        AddMethodScope(dtor, typeId, index); break;
                    case PropertyDeclarationSyntax p:
                        AddPropertyScopes(p, typeId, index); break;
                    case IndexerDeclarationSyntax ix:
                        AddIndexerScopes(ix, typeId, index); break;
                }
            }
            // NO break: a partial type has multiple declarations in one file; all contribute scopes.
        }
        return index;
    }

    private void AddMethodScope(
        BaseMethodDeclarationSyntax decl, string typeId, Dictionary<string, List<SyntaxNode>> index)
    {
        if (model.GetDeclaredSymbol(decl) is not IMethodSymbol sym) return;
        // The same scope list L1 walked (ctor initializer first, E6) so keys line up exactly.
        var scopes = SymbolTableBuilder.BodyScopes(decl);
        if (scopes.Count == 0) return;
        index[canId.Member(typeId, CanId.SignatureOf(sym))] = scopes;
    }

    private void AddPropertyScopes(
        PropertyDeclarationSyntax p, string typeId, Dictionary<string, List<SyntaxNode>> index)
    {
        if (model.GetDeclaredSymbol(p) is not IPropertySymbol sym) return;

        // Expression-bodied property `=> expr` is the getter (#get). Auto-properties have no body.
        if (p.ExpressionBody is not null)
        {
            index[canId.Member(typeId, sym.Name + "#get")] = new List<SyntaxNode> { p.ExpressionBody };
            return;
        }
        foreach (var acc in p.AccessorList?.Accessors ?? default)
        {
            string? suffix = acc.Keyword.ValueText switch
            { "get" => "#get", "set" or "init" => "#set", _ => null };
            if (suffix is null) continue;
            SyntaxNode? scope = (SyntaxNode?)acc.Body ?? acc.ExpressionBody;
            if (scope is null) continue; // auto accessor: no body, no call sites
            index[canId.Member(typeId, sym.Name + suffix)] = new List<SyntaxNode> { scope };
        }
    }

    // R5: recover an indexer's accessor scopes under the SAME keys L1 used (this[]#get / this[]#set),
    // so CallSiteKeyer walks identically on both sides.
    private void AddIndexerScopes(
        IndexerDeclarationSyntax ix, string typeId, Dictionary<string, List<SyntaxNode>> index)
    {
        if (model.GetDeclaredSymbol(ix) is not IPropertySymbol) return;
        if (ix.ExpressionBody is not null)
        {
            index[canId.Member(typeId, "this[]#get")] = new List<SyntaxNode> { ix.ExpressionBody };
            return;
        }
        foreach (var acc in ix.AccessorList?.Accessors ?? default)
        {
            string? suffix = acc.Keyword.ValueText switch
            { "get" => "#get", "set" or "init" => "#set", _ => null };
            if (suffix is null) continue;
            SyntaxNode? scope = (SyntaxNode?)acc.Body ?? acc.ExpressionBody;
            if (scope is null) continue;
            index[canId.Member(typeId, "this[]" + suffix)] = new List<SyntaxNode> { scope };
        }
    }

    /// <summary>Resolve one callable's call sites; rebuild its body with callee backfilled.</summary>
    private Callable ResolveCallable(Callable callable, List<SyntaxNode> scopes)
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
            return node; // honest unresolved gap — callee stays null, no edge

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
    /// Build the in-project callable id for a method whose declaration is in source, by walking up
    /// to its containing type and composing module/type/member ids via CanId — the same path L1
    /// used. Returns null when the method has no source declaration (metadata/library).
    /// </summary>
    private string? TryProjectCallableId(IMethodSymbol method, string sig)
    {
        var containing = method.ContainingType;
        if (containing is null) return null;

        // The file key is the method's own declaring file; for an IMPLICIT member (a synthesized
        // default constructor) the method has no syntax, so fall back to the containing type's
        // declaration — the type IS in source, which is what "in-project" means here.
        var methodRefs = method.DeclaringSyntaxReferences;
        var typeRefs = containing.DeclaringSyntaxReferences;
        var refForFile = methodRefs.Length > 0 ? methodRefs[0]
                       : typeRefs.Length > 0 ? typeRefs[0]
                       : null;
        if (refForFile is null) return null; // neither method nor type in source → library

        string fileKey = refForFile.SyntaxTree.FilePath; // L1 parsed with path: src.FileKey
        if (string.IsNullOrEmpty(fileKey)) return null;

        string moduleId = canId.Module(fileKey);
        string typeId = canId.Type(moduleId, TypePathWithinModule(containing));

        // Accessor methods (property get/set) use the #get/#set member key, not SignatureOf.
        string memberSig = method.MethodKind switch
        {
            MethodKind.PropertyGet => (method.AssociatedSymbol?.Name ?? method.Name) + "#get",
            MethodKind.PropertySet => (method.AssociatedSymbol?.Name ?? method.Name) + "#set",
            _ => sig,
        };
        return canId.Member(typeId, memberSig);
    }

    // Nested type path within a module: Outer/Inner/... using each level's name-with-arity.
    private static string TypePathWithinModule(INamedTypeSymbol type)
    {
        var parts = new Stack<string>();
        for (INamedTypeSymbol? t = type; t is not null; t = t.ContainingType)
            parts.Push(NameWithArity(t));
        return string.Join("/", parts);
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

    private static string NameWithArity(INamedTypeSymbol sym) =>
        sym.TypeParameters.Length > 0 ? $"{sym.Name}`{sym.TypeParameters.Length}" : sym.Name;
}
