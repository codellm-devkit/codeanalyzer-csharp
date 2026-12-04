using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Cansharp.Ids;
using Cansharp.Loading;
using Cansharp.Schema;

namespace Cansharp.SyntacticAnalysis;

/// <summary>
/// L1 symbol-table builder. Cohesive unit split by node kind (architecture rule 2):
/// BuildModule → AddType → AddCallable / AddField → AddCallSites. One SemanticModel-backed
/// context shared via fields. Encodes the locked C# decisions (records, delegates,
/// property/event → field + #get/#set, ref_kind, is_async/is_iterator).
/// </summary>
public sealed class SymbolTableBuilder(CanId canId)
{
    public Module BuildModule(CompilationBuilder.ParsedFile file, SemanticModel model, string assemblyName)
    {
        var spans = new SpanFactory(file.Text);
        var root = (CompilationUnitSyntax)file.Tree.GetRoot();
        var moduleId = canId.Module(file.Source.FileKey);

        var types = new Dictionary<string, TypeNode>();
        var functions = new Dictionary<string, Callable>();

        // Primary namespace of the file (first declared, else global). D10: a string field.
        string? ns = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>()
            .FirstOrDefault()?.Name.ToString();

        // Every type declaration in the file — INCLUDING nested types (R7: each becomes its own
        // module.Types entry keyed by its full nested path Outer/Inner). AddType builds the path from
        // the symbol's ContainingType chain, so a single pass over all declarations suffices.
        foreach (var typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            var (key, node) = AddType(typeDecl, model, moduleId, spans);
            if (node is null) continue;
            // R4: two partial declarations of the same type in ONE file share a key — MERGE their
            // members instead of letting the second clobber the first.
            types[key] = types.TryGetValue(key, out var existing) ? MergeTypes(existing, node) : node;
        }
        foreach (var delDecl in root.DescendantNodes().OfType<DelegateDeclarationSyntax>())
        {
            var (key, node) = AddDelegate(delDecl, model, moduleId, spans);
            if (node is not null) types[key] = node;
        }

        // D18: top-level statements synthesize a `Program` type with a `<Main>$` callable.
        // The compiler wraps a top-level-statement file in exactly this shape; without it the
        // file's entire body (DI wiring, middleware, endpoint mapping) is invisible.
        var globals = root.Members.OfType<GlobalStatementSyntax>().ToList();
        if (globals.Count > 0)
        {
            var (progKey, progNode) = SynthesizeProgram(globals, moduleId, spans, model);
            types[progKey] = progNode;
        }

        return new Module
        {
            Id = moduleId,
            Namespace = ns,
            Project = assemblyName,
            Source = file.Text,
            Imports = CollectImports(root),
            Types = types,
            Functions = functions, // empty for C# (every callable has a containing type)
            ContentHash = ContentHash(file.Text),
        };
    }

    // ---- types ----

    private (string key, TypeNode? node) AddType(
        BaseTypeDeclarationSyntax decl, SemanticModel model, string moduleId, SpanFactory spans)
    {
        if (model.GetDeclaredSymbol(decl) is not INamedTypeSymbol sym) return (decl.Identifier.Text, null);

        // Full nested path (Outer/Inner) so a nested type gets a distinct, L2-joinable id. For a
        // top-level type this is just its own name-with-arity.
        string typeName = TypePath(sym);
        string typeId = canId.Type(moduleId, typeName);
        string kind = TypeKind(decl, sym);

        var callables = new Dictionary<string, Callable>();
        var fields = new Dictionary<string, FieldNode>();

        foreach (var member in decl.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            // Only direct members of THIS type.
            if (member.Parent != decl) continue;
            switch (member)
            {
                case MethodDeclarationSyntax m:
                    AddCallable(m, model, typeId, spans, callables); break;
                case ConstructorDeclarationSyntax c:
                    AddCallable(c, model, typeId, spans, callables); break;
                // E7: operators, conversion operators and finalizers are ordinary methods to the
                // CLR (op_Addition, op_Implicit, Finalize) — same id formatter, bodies walked.
                case OperatorDeclarationSyntax op:
                    AddCallable(op, model, typeId, spans, callables); break;
                case ConversionOperatorDeclarationSyntax conv:
                    AddCallable(conv, model, typeId, spans, callables); break;
                case DestructorDeclarationSyntax dtor:
                    AddCallable(dtor, model, typeId, spans, callables); break;
                case PropertyDeclarationSyntax p:
                    AddProperty(p, model, typeId, spans, fields, callables); break;
                case IndexerDeclarationSyntax ix:
                    AddIndexer(ix, model, typeId, spans, callables); break;
                case EventDeclarationSyntax e:
                    AddEvent(e, model, typeId, spans, fields, callables); break;
                case FieldDeclarationSyntax f:
                    AddPlainField(f, model, typeId, spans, fields); break;
                // E1: `event T X, Y;` — the common event form (EventFieldDeclarationSyntax is a
                // sibling of FieldDeclarationSyntax, not a subtype).
                case EventFieldDeclarationSyntax ef:
                    AddFieldLikeEvent(ef, model, typeId, spans, fields); break;
            }
        }

        // D-L2-implicit-ctor: a type with no explicitly-declared instance constructor gets the
        // compiler's implicit `.ctor()` as a span-less callable, so `new T()` resolves to an
        // in-project id (not @external) — matters for enterprise DI. Java-precedent (implicit
        // callables carry no span). Excludes static/abstract shells and interfaces, and records,
        // whose primary constructor Roslyn already surfaces.
        AddImplicitConstructor(sym, decl, typeId, callables);

        // D-records: primary-constructor positional parameters.
        List<Parameter>? positional = null;
        if (decl is RecordDeclarationSyntax { ParameterList: { } pl })
            positional = pl.Parameters.Select(pp => ToParameter(pp, model, spans)).ToList();

        var node = new TypeNode
        {
            Id = typeId,
            Kind = kind,
            Span = spans.From(decl),
            BaseTypes = BaseTypeIds(sym),
            Interfaces = InterfaceIds(sym),
            Modifiers = Modifiers(decl.Modifiers),
            Decorators = Attributes(decl.AttributeLists, spans),
            PositionalParameters = positional,
            Namespace = sym.ContainingNamespace?.ToDisplayString(),
            Callables = callables.Count > 0 ? callables : null,
            Fields = fields.Count > 0 ? fields : null,
        };
        return (typeName, node);
    }

    // D-delegate: a named function-type declared at type scope.
    private (string key, TypeNode? node) AddDelegate(
        DelegateDeclarationSyntax decl, SemanticModel model, string moduleId, SpanFactory spans)
    {
        if (model.GetDeclaredSymbol(decl) is not INamedTypeSymbol sym) return (decl.Identifier.Text, null);
        string name = NameWithArity(sym);
        string ret = decl.ReturnType.ToString();
        string invoke = $"({string.Join(",", decl.ParameterList.Parameters.Select(p => p.Type?.ToString() ?? "?"))})->{ret}";
        var node = new TypeNode
        {
            Id = canId.Type(moduleId, name),
            Kind = "delegate",
            Span = spans.From(decl),
            Modifiers = Modifiers(decl.Modifiers),
            InvokeSignature = invoke,
            Namespace = sym.ContainingNamespace?.ToDisplayString(),
        };
        return (name, node);
    }

    // D18: synthesize the compiler's Program/<Main>$ wrapper for a top-level-statement file.
    private (string key, TypeNode node) SynthesizeProgram(
        List<GlobalStatementSyntax> globals, string moduleId, SpanFactory spans, SemanticModel model)
    {
        const string typeName = "Program";
        const string sig = "<Main>$(System.String[])System.Void";
        string typeId = canId.Type(moduleId, typeName);

        // One synthetic span covering the whole run of top-level statements.
        var firstLoc = globals[0].GetLocation();
        var lastLoc = globals[^1].GetLocation();
        var mainSpan = SynthSpan(firstLoc, lastLoc, spans);

        var body = BuildCallSitesFromNodes(globals, spans, model);

        var main = new Callable
        {
            Id = canId.Member(typeId, sig),
            Kind = "method",
            Signature = sig,
            Span = mainSpan,
            ReturnType = "System.Void",
            Modifiers = new List<string> { "static" }, // the synthesized entrypoint
            Body = body,
        };

        var node = new TypeNode
        {
            Id = typeId,
            Kind = "class",
            Span = mainSpan,
            Modifiers = new List<string> { "synthesized" }, // marks the compiler-synthesized wrapper
            Callables = new Dictionary<string, Callable> { [sig] = main },
        };
        return (typeName, node);
    }

    private static Schema.Span SynthSpan(
        Microsoft.CodeAnalysis.Location first, Microsoft.CodeAnalysis.Location last, SpanFactory spans)
    {
        var s = spans.From(first);
        var e = spans.From(last);
        return new Schema.Span { Start = s.Start, End = e.End, Bytes = new[] { s.Bytes[0], e.Bytes[1] } };
    }

    private static string TypeKind(BaseTypeDeclarationSyntax decl, INamedTypeSymbol sym) => decl switch
    {
        // D-records: record / record_struct as first-class kinds.
        RecordDeclarationSyntax r =>
            r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record_struct" : "record",
        StructDeclarationSyntax => "struct",
        InterfaceDeclarationSyntax => "interface",
        EnumDeclarationSyntax => "enum",
        _ => "class",
    };

    // ---- callables ----

    private void AddCallable(
        BaseMethodDeclarationSyntax decl, SemanticModel model, string typeId,
        SpanFactory spans, Dictionary<string, Callable> callables)
    {
        if (model.GetDeclaredSymbol(decl) is not IMethodSymbol sym) return;
        string sig = CanId.SignatureOf(sym);
        callables[sig] = BuildCallable(sym, decl, decl.Body, decl.ExpressionBody, typeId, sig, spans, model);
    }

    // D-L2-implicit-ctor: emit the compiler-synthesized parameterless constructor as a span-less,
    // body-less callable when the type declares no instance constructor of its own. Keyed by the
    // one CanId.SignatureOf so `new T()` at L2 backfills to this exact id.
    private void AddImplicitConstructor(
        INamedTypeSymbol sym, BaseTypeDeclarationSyntax decl, string typeId,
        Dictionary<string, Callable> callables)
    {
        // Only reference-ish types that can be `new`-ed with no args and declare no ctor.
        // E2: enums are not new-able through a constructor; Roslyn still reports one, skip it.
        if (sym.IsStatic || sym.IsAbstract
            || sym.TypeKind is Microsoft.CodeAnalysis.TypeKind.Interface or Microsoft.CodeAnalysis.TypeKind.Enum) return;
        if (decl is InterfaceDeclarationSyntax) return;

        var implicitCtor = sym.InstanceConstructors.FirstOrDefault(
            c => c.IsImplicitlyDeclared && c.Parameters.Length == 0);
        if (implicitCtor is null) return;

        string sig = CanId.SignatureOf(implicitCtor);   // ".ctor()"
        if (callables.ContainsKey(sig)) return;         // defensive: never overwrite a real ctor

        callables[sig] = new Callable
        {
            Id = canId.Member(typeId, sig),
            Kind = "constructor",
            Signature = sig,
            Span = null,                                 // implicit callables carry no span (keystone)
            Modifiers = new List<string> { "implicit" },
            // no body, no parameters
        };
    }

    private Callable BuildCallable(
        IMethodSymbol sym, SyntaxNode decl, BlockSyntax? body, ArrowExpressionClauseSyntax? arrow,
        string typeId, string sig, SpanFactory spans, SemanticModel model)
    {
        bool isIterator = body is not null && body.DescendantNodes()
            .OfType<YieldStatementSyntax>().Any();

        // E3: instance and static constructors are both kind "constructor".
        bool isCtor = sym.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor;
        var method = decl as BaseMethodDeclarationSyntax;
        return new Callable
        {
            Id = canId.Member(typeId, sig),
            Kind = isCtor ? "constructor" : "method",
            Signature = sig,
            Span = spans.From(decl),
            Parameters = sym.Parameters.Select(p => ToParameter(p)).ToList() is { Count: > 0 } ps ? ps : null,
            ReturnType = isCtor ? null : sym.ReturnType.ToDisplayString(),
            Modifiers = Modifiers(method?.Modifiers ?? default),
            // E5: method/constructor attributes ([HttpGet], [Fact], ...) — the existing slot.
            Decorators = method is null ? null : Attributes(method.AttributeLists, spans),
            IsAsync = sym.IsAsync,
            IsIterator = isIterator,
            Body = BuildCallSitesFromNodes(BodyScopes(decl), spans, model),
        };
    }

    // ---- fields / properties / events (D-props) ----

    private void AddProperty(
        PropertyDeclarationSyntax p, SemanticModel model, string typeId, SpanFactory spans,
        Dictionary<string, FieldNode> fields, Dictionary<string, Callable> callables)
    {
        if (model.GetDeclaredSymbol(p) is not IPropertySymbol sym) return;

        // An expression-bodied property (`public string P => expr;`) is a getter with a body —
        // NOT an auto-property. Auto = has an AccessorList whose accessors all have no body.
        bool isExpressionBodied = p.ExpressionBody is not null;
        bool isAuto = !isExpressionBodied
            && (p.AccessorList?.Accessors.All(a => a.Body is null && a.ExpressionBody is null) ?? false);

        fields[sym.Name] = new FieldNode
        {
            Id = canId.Member(typeId, sym.Name),
            Kind = "property",
            Type = sym.Type.ToDisplayString(),
            Modifiers = Modifiers(p.Modifiers),
            Span = spans.From(p),
            IsAuto = isAuto,
        };

        // Non-auto accessors ALSO appear as callables keyed Name#get / Name#set (D-props).
        // Recorded as a divergence from TS getter|setter kinds in SCHEMA_DECISIONS.md.
        if (isAuto) return;

        if (isExpressionBodied)
        {
            // `=> expr` is the getter.
            string asig = sym.Name + "#get";
            callables[asig] = new Callable
            {
                Id = canId.Member(typeId, asig),
                Kind = "method",
                Signature = asig,
                Span = spans.From(p.ExpressionBody!),
                ReturnType = sym.Type.ToDisplayString(),
                Body = BuildCallSites(null, p.ExpressionBody, spans, model),
            };
            return;
        }

        foreach (var acc in p.AccessorList?.Accessors ?? default)
        {
            string suffix = acc.Keyword.ValueText switch { "get" => "#get", "set" or "init" => "#set", _ => null! };
            if (suffix is null) continue;
            string asig = sym.Name + suffix;
            callables[asig] = new Callable
            {
                Id = canId.Member(typeId, asig),
                Kind = "method",
                Signature = asig,
                Span = spans.From(acc),
                ReturnType = suffix == "#get" ? sym.Type.ToDisplayString() : "System.Void",
                Body = BuildCallSites(acc.Body, acc.ExpressionBody, spans, model),
            };
        }
    }

    // R5: an indexer (`this[int i] { get {..} set {..} }`, or expression-bodied `this[..] => expr`)
    // — its accessor bodies hold call sites. Keyed `this[]#get` / `this[]#set` (one indexer per type
    // in practice; overloaded indexers would collide but are rare). Mirrors AddProperty; the matching
    // L2 scope is recovered in CallResolver.AddIndexerScopes so the keyer stays in lockstep.
    private void AddIndexer(
        IndexerDeclarationSyntax ix, SemanticModel model, string typeId, SpanFactory spans,
        Dictionary<string, Callable> callables)
    {
        if (model.GetDeclaredSymbol(ix) is not IPropertySymbol sym) return;

        if (ix.ExpressionBody is not null)
        {
            callables["this[]#get"] = new Callable
            {
                Id = canId.Member(typeId, "this[]#get"),
                Kind = "method",
                Signature = "this[]#get",
                Span = spans.From(ix.ExpressionBody),
                ReturnType = sym.Type.ToDisplayString(),
                Body = BuildCallSites(null, ix.ExpressionBody, spans, model),
            };
            return;
        }
        foreach (var acc in ix.AccessorList?.Accessors ?? default)
        {
            string suffix = acc.Keyword.ValueText switch { "get" => "#get", "set" or "init" => "#set", _ => null! };
            if (suffix is null) continue;
            string asig = "this[]" + suffix;
            callables[asig] = new Callable
            {
                Id = canId.Member(typeId, asig),
                Kind = "method",
                Signature = asig,
                Span = spans.From(acc),
                ReturnType = suffix == "#get" ? sym.Type.ToDisplayString() : "System.Void",
                Body = BuildCallSites(acc.Body, acc.ExpressionBody, spans, model),
            };
        }
    }

    // R4: merge two partial declarations of one type (same file) — union their callables and fields.
    // Later-declaration wins on a key tie (rare; the compiler forbids duplicate members anyway).
    private static TypeNode MergeTypes(TypeNode a, TypeNode b)
    {
        Dictionary<string, T>? Union<T>(Dictionary<string, T>? x, Dictionary<string, T>? y)
        {
            if (x is null) return y;
            if (y is null) return x;
            var m = new Dictionary<string, T>(x);
            foreach (var (k, v) in y) m[k] = v;
            return m;
        }
        return a with
        {
            Callables = Union(a.Callables, b.Callables),
            Fields = Union(a.Fields, b.Fields),
        };
    }

    // Nested type path within a module: Outer/Inner/... using each level's name-with-arity. Matches
    // CallResolver.TypePathWithinModule so L1 ids and L2 resolution join exactly.
    private static string TypePath(INamedTypeSymbol sym)
    {
        var parts = new Stack<string>();
        for (INamedTypeSymbol? t = sym; t is not null; t = t.ContainingType)
            parts.Push(NameWithArity(t));
        return string.Join("/", parts);
    }

    private void AddEvent(
        EventDeclarationSyntax e, SemanticModel model, string typeId, SpanFactory spans,
        Dictionary<string, FieldNode> fields, Dictionary<string, Callable> callables)
    {
        if (model.GetDeclaredSymbol(e) is not IEventSymbol sym) return;
        fields[sym.Name] = new FieldNode
        {
            Id = canId.Member(typeId, sym.Name),
            Kind = "event",
            Type = sym.Type.ToDisplayString(),
            Modifiers = Modifiers(e.Modifiers),
            Span = spans.From(e),
            IsAuto = false,
        };
    }

    // E1: field-like events. The compiler synthesizes add/remove and the backing delegate field,
    // so is_auto (D-props: compiler-synthesized backing) and no #add/#remove callables.
    private void AddFieldLikeEvent(
        EventFieldDeclarationSyntax ef, SemanticModel model, string typeId, SpanFactory spans,
        Dictionary<string, FieldNode> fields)
    {
        foreach (var v in ef.Declaration.Variables)
        {
            if (model.GetDeclaredSymbol(v) is not IEventSymbol sym) continue;
            fields[sym.Name] = new FieldNode
            {
                Id = canId.Member(typeId, sym.Name),
                Kind = "event",
                Type = sym.Type.ToDisplayString(),
                Modifiers = Modifiers(ef.Modifiers),
                Span = spans.From(v),
                IsAuto = true,
            };
        }
    }

    private void AddPlainField(
        FieldDeclarationSyntax f, SemanticModel model, string typeId, SpanFactory spans,
        Dictionary<string, FieldNode> fields)
    {
        foreach (var v in f.Declaration.Variables)
        {
            if (model.GetDeclaredSymbol(v) is not IFieldSymbol sym) continue;
            fields[sym.Name] = new FieldNode
            {
                Id = canId.Member(typeId, sym.Name),
                Kind = "field",
                Type = sym.Type.ToDisplayString(),
                Modifiers = Modifiers(f.Modifiers),
                Span = spans.From(v),
            };
        }
    }

    // ---- call sites (L1 body: call nodes only, callee:null) ----

    private static Dictionary<string, BodyNode>? BuildCallSites(
        BlockSyntax? body, ArrowExpressionClauseSyntax? arrow, SpanFactory spans, SemanticModel model)
    {
        SyntaxNode? scope = (SyntaxNode?)body ?? arrow;
        if (scope is null) return null;
        return BuildCallSitesFromNodes(new[] { scope }, spans, model);
    }

    /// <summary>
    /// The syntax scopes whose call sites belong to a method-like declaration, in source order:
    /// a constructor's `: base(..)`/`: this(..)` initializer (E6) first, then its block or arrow
    /// body. CallResolver uses this same routine so L1 and L2 key identically.
    /// </summary>
    public static List<SyntaxNode> BodyScopes(SyntaxNode decl)
    {
        var scopes = new List<SyntaxNode>(2);
        if (decl is ConstructorDeclarationSyntax { Initializer: { } init }) scopes.Add(init);
        if (decl is BaseMethodDeclarationSyntax m)
        {
            if (m.Body is not null) scopes.Add(m.Body);
            else if (m.ExpressionBody is not null) scopes.Add(m.ExpressionBody);
        }
        return scopes;
    }

    // Shared invocation collector over one or more syntax scopes (used by ordinary callable
    // bodies and by the D18 synthesized <Main>$ over top-level statements). Keying is delegated to
    // CallSiteKeyer so L1 (recording) and L2 (callee backfill) cannot drift.
    private static Dictionary<string, BodyNode>? BuildCallSitesFromNodes(
        IEnumerable<SyntaxNode> scopes, SpanFactory spans, SemanticModel model)
    {
        var result = new Dictionary<string, BodyNode>();
        foreach (var site in CallSiteKeyer.Walk(scopes, model))
        {
            result[site.Key] = new BodyNode
            {
                Kind = "call",
                Span = spans.From(site.Location),
                Callee = null,                       // the one refinement slot; backfilled at L2
                Arguments = null,
                IsConstructorCall = site.IsConstructor,  // syntactic fact, known at L1
            };
        }
        return result.Count > 0 ? result : null;
    }

    // ---- shared helpers ----

    private Parameter ToParameter(IParameterSymbol p) => new()
    {
        Name = p.Name,
        Type = p.Type.ToDisplayString(),
        IsVariadic = p.IsParams,
        RefKind = RefKindOf(p.RefKind),
    };

    private Parameter ToParameter(ParameterSyntax p, SemanticModel model, SpanFactory spans)
    {
        var sym = model.GetDeclaredSymbol(p);
        return new Parameter
        {
            Name = p.Identifier.Text,
            Type = sym?.Type.ToDisplayString() ?? p.Type?.ToString() ?? "?",
            Span = spans.From(p),
            RefKind = sym is not null ? RefKindOf(sym.RefKind) : null,
        };
    }

    // D-refkind: ref | out | in | ref_readonly; absent (null) = by value.
    private static string? RefKindOf(RefKind rk) => rk switch
    {
        RefKind.Ref => "ref",
        RefKind.Out => "out",
        RefKind.In => "in",
        RefKind.RefReadOnlyParameter => "ref_readonly",
        _ => null,
    };

    private static List<string>? Modifiers(SyntaxTokenList mods) =>
        mods.Count > 0 ? mods.Select(m => m.ValueText).ToList() : null;

    private static List<Decorator>? Attributes(SyntaxList<AttributeListSyntax> lists, SpanFactory spans)
    {
        var all = lists.SelectMany(l => l.Attributes).Select(a => new Decorator
        {
            Name = a.Name.ToString(),
            Args = a.ArgumentList?.Arguments.Select(ar => ar.ToString()).ToList(),
            Span = spans.From(a),
        }).ToList();
        return all.Count > 0 ? all : null;
    }

    private static List<Import>? CollectImports(CompilationUnitSyntax root)
    {
        var usings = root.DescendantNodes().OfType<UsingDirectiveSyntax>().Select(u => new Import
        {
            Name = u.Name?.ToString() ?? u.NamespaceOrType?.ToString() ?? "",
            Alias = u.Alias?.Name.Identifier.Text,
        }).Where(i => i.Name.Length > 0).ToList();
        return usings.Count > 0 ? usings : null;
    }

    private static List<string>? BaseTypeIds(INamedTypeSymbol sym)
    {
        if (sym.BaseType is { SpecialType: not SpecialType.System_Object and not SpecialType.System_ValueType } bt)
            return new List<string> { bt.ToDisplayString() };
        return null;
    }

    private static List<string>? InterfaceIds(INamedTypeSymbol sym) =>
        sym.Interfaces.Length > 0 ? sym.Interfaces.Select(i => i.ToDisplayString()).ToList() : null;

    private static string NameWithArity(INamedTypeSymbol sym) =>
        sym.TypeParameters.Length > 0 ? $"{sym.Name}`{sym.TypeParameters.Length}" : sym.Name;

    private static string ContentHash(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(bytes)[..16];
    }
}
