using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Cansharp.Ids;
using Cansharp.Schema;

namespace Cansharp.SyntacticAnalysis;

/// <summary>
/// L1 symbol-table builder. Cohesive unit split by node kind (architecture rule 2):
/// BuildModule → BuildType (recursive, symbol-driven) → AddCallable / AddField → call sites.
///
/// Types are built per SYMBOL, not per declaration (spec §4.2–4.3, §4.7): a type is emitted once,
/// under its owner module (TypeIdentity), gathering the members of every declaration — in any file
/// — and its nested types recursively into <c>types{}</c>. Members written outside the owner file
/// carry <c>declared_in</c> and spans into that file.
///
/// Every callable body's syntax scopes are recorded in <see cref="Scopes"/> (keyed by callable id,
/// with the SemanticModel of the file they live in), so the L2 resolver walks exactly what L1
/// walked: call-site keys are in lockstep by construction.
/// </summary>
public sealed class SymbolTableBuilder(CanId canId, TypeIdentity identity)
{
    public readonly record struct BodyScope(List<SyntaxNode> Nodes, SemanticModel Model);

    /// <summary>callable id → the scopes its body call sites were collected from (L1 → L2 handoff).</summary>
    public Dictionary<string, BodyScope> Scopes { get; } = new(StringComparer.Ordinal);

    // Where a member is being read from: its file (model + spans), its type id, and declared_in.
    private readonly record struct Ctx(FileContext File, string TypeId, string? DeclaredIn)
    {
        public SemanticModel Model => File.Model;
        public SpanFactory Spans => File.Spans;
    }

    public Module BuildModule(FileContext file)
    {
        var root = (CompilationUnitSyntax)file.Tree.GetRoot();
        var moduleId = canId.Module(file.FileKey);
        var types = new Dictionary<string, TypeNode>();

        // Primary namespace of the file (first declared, else global). D10: a string field.
        string? ns = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>()
            .FirstOrDefault()?.Name.ToString();

        // Top-level type symbols declared in this file, once each, and only where this file owns
        // them (§4.7). Nested types are built by their enclosing type, never here.
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var decl in root.DescendantNodes().Where(n => n is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
        {
            if (file.Model.GetDeclaredSymbol(decl) is not INamedTypeSymbol sym) continue;
            if (sym.ContainingType is not null || !seen.Add(sym)) continue;
            if (identity.Merges(sym))
            {
                if (identity.OwnerFileKey(sym) != file.FileKey) continue;
                types[TypeIdentity.Key(sym)] = BuildType(sym, identity.TypeId(sym)!, file.FileKey, restrictFile: null);
            }
            else // duplicate non-partial declarations: this file's declaration(s) only, owned here
                types[TypeIdentity.Key(sym)] = BuildType(sym, identity.TypeId(sym, file.FileKey)!, file.FileKey, restrictFile: file.FileKey);
        }

        // D18: top-level statements synthesize a `Program` type with a `<Main>$` callable — unless
        // the project also declares `partial class Program`: then it is that one type (§4.7), and its
        // node (built by its owner) carries <Main>$ with declared_in.
        var globals = root.Members.OfType<GlobalStatementSyntax>().ToList();
        var program = globals.Count > 0 ? TypeIdentity.TopLevelProgram(file) : null;
        if (globals.Count > 0 && (program is null || identity.Declarations(program).Count == 0))
        {
            var main = SynthesizeMain(globals, canId.Type(moduleId, "Program"), file, declaredIn: null);
            types["Program"] = types.TryGetValue("Program", out var declared)
                ? declared with { Callables = With(declared.Callables, main) }
                : new TypeNode
                {
                    Id = canId.Type(moduleId, "Program"),
                    Kind = "class",
                    Span = main.Span!,
                    Modifiers = new List<string> { "synthesized" },
                    Callables = new Dictionary<string, Callable> { [main.Signature] = main },
                };
        }

        return new Module
        {
            Id = moduleId,
            Namespace = ns,
            Project = file.AssemblyName,
            Source = file.Text,
            Imports = CollectImports(root),
            Types = types,
            Functions = new Dictionary<string, Callable>(), // empty for C# (every callable has a type)
            ContentHash = ContentHash(file.Text),
        };
    }

    private static Dictionary<string, Callable> With(Dictionary<string, Callable>? xs, Callable c)
    {
        var d = xs is null ? new Dictionary<string, Callable>() : new Dictionary<string, Callable>(xs);
        d[c.Signature] = c;
        return d;
    }

    // ---- types ----

    /// <summary>
    /// Build one type node from ALL its declarations (same file or not), with nested types
    /// recursively under it. <paramref name="ownerFileKey"/> is the module the node lives in.
    /// </summary>
    private TypeNode BuildType(INamedTypeSymbol sym, string typeId, string ownerFileKey, string? restrictFile)
    {
        var decls = identity.Declarations(sym, restrictFile);
        var (primaryDecl, primaryFile) = decls.FirstOrDefault(d => d.File.FileKey == ownerFileKey) is { Decl: not null } p
            ? p : decls[0];
        string? typeDeclaredIn = primaryFile.FileKey != ownerFileKey ? primaryFile.FileKey : null;

        if (primaryDecl is DelegateDeclarationSyntax del)
            return BuildDelegate(sym, del, typeId, primaryFile, typeDeclaredIn);

        var callables = new Dictionary<string, Callable>();
        var fields = new Dictionary<string, FieldNode>();
        var nested = new Dictionary<string, TypeNode>();
        var nestedSeen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var modifiers = new List<string>();
        var decorators = new List<Decorator>();
        List<Parameter>? positional = null;
        // §4.9 initializers: (file, is_static, expression) in source order across declarations.
        var inits = new List<(FileContext File, bool Static, SyntaxNode Expr)>();

        foreach (var (declNode, file) in decls)
        {
            var decl = (BaseTypeDeclarationSyntax)declNode;
            var ctx = new Ctx(file, typeId, file.FileKey != ownerFileKey ? file.FileKey : null);
            foreach (var m in decl.Modifiers.Select(t => t.ValueText))
                if (!modifiers.Contains(m)) modifiers.Add(m);
            decorators.AddRange(Attributes(decl.AttributeLists, file.Spans) ?? new());
            if (positional is null && decl is RecordDeclarationSyntax { ParameterList: { } pl })
                positional = pl.Parameters.Select(pp => ToParameter(pp, file.Model, file.Spans)).ToList();

            foreach (var member in decl.ChildNodes().OfType<MemberDeclarationSyntax>())
            {
                switch (member)
                {
                    case MethodDeclarationSyntax m: AddCallable(m, ctx, callables); break;
                    case ConstructorDeclarationSyntax c: AddCallable(c, ctx, callables); break;
                    // E7: operators, conversions and finalizers are ordinary CLR methods.
                    case OperatorDeclarationSyntax op: AddCallable(op, ctx, callables); break;
                    case ConversionOperatorDeclarationSyntax conv: AddCallable(conv, ctx, callables); break;
                    case DestructorDeclarationSyntax dtor: AddCallable(dtor, ctx, callables); break;
                    case PropertyDeclarationSyntax pr: AddProperty(pr, ctx, fields, callables); break;
                    case IndexerDeclarationSyntax ix: AddIndexer(ix, ctx, callables); break;
                    case EventDeclarationSyntax e: AddEvent(e, ctx, fields, callables); break;
                    case FieldDeclarationSyntax f: AddPlainField(f, ctx, fields); break;
                    case EventFieldDeclarationSyntax ef: AddFieldLikeEvent(ef, ctx, fields); break;
                    // §4.3: a nested type lives under its enclosing type, once per symbol.
                    case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                        if (file.Model.GetDeclaredSymbol(member) is INamedTypeSymbol ns && nestedSeen.Add(ns))
                        {
                            string key = TypeIdentity.Key(ns);
                            nested[key] = BuildType(ns, canId.Type(typeId, CanId.Encode(key)), ownerFileKey, restrictFile);
                        }
                        break;
                }
                CollectInitializers(member, file, inits);
            }

            // §4.9: a primary constructor (class/struct/record/record struct) declared on this part.
            if (decl is TypeDeclarationSyntax { ParameterList: { } plist } td)
                AddPrimaryConstructor(sym, td, plist, ctx, callables);
        }

        AddInitializers(decls, inits, typeId, ownerFileKey, callables);

        // A declared `partial class Program` also owns the project's top-level statements.
        foreach (var tls in identity.TopLevelStatementFiles(sym))
        {
            if (restrictFile is not null && tls.FileKey != restrictFile) continue;
            var globals = ((CompilationUnitSyntax)tls.Tree.GetRoot()).Members.OfType<GlobalStatementSyntax>().ToList();
            var main = SynthesizeMain(globals, typeId, tls, tls.FileKey != ownerFileKey ? tls.FileKey : null);
            callables[main.Signature] = main;
        }

        AddImplicitConstructor(sym, typeId, callables);

        return new TypeNode
        {
            Id = typeId,
            Kind = TypeKind((BaseTypeDeclarationSyntax)primaryDecl),
            Span = primaryFile.Spans.From(primaryDecl),
            BaseTypes = BaseTypeIds(sym),
            Interfaces = InterfaceIds(sym),
            Modifiers = modifiers.Count > 0 ? modifiers : null,
            Decorators = decorators.Count > 0 ? decorators : null,
            PositionalParameters = positional,
            // §4.7: every declaration site, only when there is more than one.
            Parts = decls.Count > 1
                ? decls.Select(d => new TypePart { File = d.File.FileKey, Span = d.File.Spans.From(d.Decl) }).ToList()
                : null,
            Namespace = sym.ContainingNamespace?.ToDisplayString(),
            Callables = callables.Count > 0 ? callables : null,
            Fields = fields.Count > 0 ? fields : null,
            Types = nested.Count > 0 ? nested : null,
            DeclaredIn = typeDeclaredIn,
        };
    }

    // D-delegate: a named function-type declared at type scope.
    private static TypeNode BuildDelegate(
        INamedTypeSymbol sym, DelegateDeclarationSyntax decl, string typeId, FileContext file, string? declaredIn)
    {
        string invoke = $"({string.Join(",", decl.ParameterList.Parameters.Select(p => p.Type?.ToString() ?? "?"))})->{decl.ReturnType}";
        return new TypeNode
        {
            Id = typeId,
            Kind = "delegate",
            Span = file.Spans.From(decl),
            Modifiers = Modifiers(decl.Modifiers),
            InvokeSignature = invoke,
            Namespace = sym.ContainingNamespace?.ToDisplayString(),
            DeclaredIn = declaredIn,
        };
    }

    // D18: the compiler's Program/<Main>$ entrypoint over a file's top-level statements.
    private Callable SynthesizeMain(List<GlobalStatementSyntax> globals, string typeId, FileContext file, string? declaredIn)
    {
        const string sig = "<Main>$(System.String[])System.Void";
        var s = file.Spans.From(globals[0].GetLocation());
        var e = file.Spans.From(globals[^1].GetLocation());
        string id = canId.Member(typeId, sig);
        return new Callable
        {
            Id = id,
            Kind = "method",
            Signature = sig,
            Span = new Schema.Span { Start = s.Start, End = e.End, Bytes = new[] { s.Bytes[0], e.Bytes[1] } },
            ReturnType = "System.Void",
            Modifiers = new List<string> { "static" },
            DeclaredIn = declaredIn,
            Body = Body(id, globals.Cast<SyntaxNode>().ToList(), file),
        };
    }

    private static string TypeKind(BaseTypeDeclarationSyntax decl) => decl switch
    {
        RecordDeclarationSyntax r =>
            r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record_struct" : "record",
        StructDeclarationSyntax => "struct",
        InterfaceDeclarationSyntax => "interface",
        EnumDeclarationSyntax => "enum",
        _ => "class",
    };

    // ---- callables ----

    private void AddCallable(BaseMethodDeclarationSyntax decl, Ctx ctx, Dictionary<string, Callable> callables)
    {
        if (ctx.Model.GetDeclaredSymbol(decl) is not IMethodSymbol sym) return;
        // A partial method's defining declaration yields to its implementation (which has the body).
        if (sym.IsPartialDefinition && sym.PartialImplementationPart is not null) return;
        string sig = CanId.SignatureOf(sym);
        callables[sig] = BuildCallable(sym, decl, ctx, sig);
    }

    // §4.9 decision 11/19: a primary constructor is a source callable `.ctor(<params>)` spanning its
    // parameter list; its body is the `: Base(args)` constructor call (decision 19) and that call's
    // argument call sites.
    private void AddPrimaryConstructor(INamedTypeSymbol sym, TypeDeclarationSyntax td, ParameterListSyntax plist,
        Ctx ctx, Dictionary<string, Callable> callables)
    {
        var ctor = sym.InstanceConstructors.FirstOrDefault(c => !c.IsImplicitlyDeclared
            && c.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == td.SyntaxTree && r.Span.Contains(plist.Span)));
        if (ctor is null) return;
        string sig = CanId.SignatureOf(ctor);
        string id = canId.Member(ctx.TypeId, sig);
        var scopes = td.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().Cast<SyntaxNode>().Take(1).ToList()
                     ?? new List<SyntaxNode>();
        callables[sig] = new Callable
        {
            Id = id,
            Kind = "constructor",
            Signature = sig,
            Span = ctx.Spans.From(plist),
            Parameters = ctor.Parameters.Select(ToParameter).ToList() is { Count: > 0 } ps ? ps : null,
            DeclaredIn = ctx.DeclaredIn,
            Body = Body(id, scopes, ctx.File),
        };
    }

    // §4.9 decision 12/20: the initializer expressions a member contributes, tagged static/instance.
    private static void CollectInitializers(MemberDeclarationSyntax member, FileContext file,
        List<(FileContext File, bool Static, SyntaxNode Expr)> inits)
    {
        bool IsStatic(SyntaxTokenList mods) => mods.Any(m => m.ValueText is "static" or "const");
        switch (member)
        {
            case BaseFieldDeclarationSyntax f:   // fields and field-like events
                foreach (var v in f.Declaration.Variables)
                    if (v.Initializer is { } init) inits.Add((file, IsStatic(f.Modifiers), init.Value));
                break;
            case PropertyDeclarationSyntax { Initializer: { } pinit } p:
                inits.Add((file, IsStatic(p.Modifiers), pinit.Value));
                break;
        }
    }

    /// <summary>
    /// <c>&lt;clinit&gt;()</c> / <c>&lt;init&gt;()</c> for the owner file's initializers, and
    /// <c>&lt;clinit&gt;$N()</c> / <c>&lt;init&gt;$N()</c> (N = the file's first 1-based position in
    /// <c>parts</c>) for another declaring file's, so every call node's span indexes one file. Emitted
    /// only when the initializers hold at least one call site.
    /// </summary>
    private void AddInitializers(List<(SyntaxNode Decl, FileContext File)> decls,
        List<(FileContext File, bool Static, SyntaxNode Expr)> inits, string typeId, string ownerFileKey,
        Dictionary<string, Callable> callables)
    {
        if (inits.Count == 0) return;
        var position = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < decls.Count; i++) position.TryAdd(decls[i].File.FileKey, i + 1);

        foreach (var group in inits.GroupBy(x => (x.File.FileKey, x.Static)).OrderBy(g => position[g.Key.FileKey]).ThenBy(g => !g.Key.Static))
        {
            var file = group.First().File;
            bool owner = file.FileKey == ownerFileKey;
            string sig = (group.Key.Static ? "<clinit>" : "<init>") + (owner ? "" : $"${position[file.FileKey]}") + "()";
            string id = canId.Member(typeId, sig);
            var body = Body(id, group.Select(x => x.Expr).ToList(), file);
            if (body is null) continue;
            callables[sig] = new Callable
            {
                Id = id,
                Kind = "initializer",
                Signature = sig,
                Span = null,
                IsImplicit = true,
                DeclaredIn = owner ? null : file.FileKey,
                Body = body,
            };
        }
    }

    // D-L2-implicit-ctor: the compiler-synthesized parameterless constructor, once per type.
    private void AddImplicitConstructor(INamedTypeSymbol sym, string typeId, Dictionary<string, Callable> callables)
    {
        // E2: enums are not new-able through a constructor; interfaces/static/abstract have none.
        if (sym.IsStatic || sym.IsAbstract
            || sym.TypeKind is Microsoft.CodeAnalysis.TypeKind.Interface or Microsoft.CodeAnalysis.TypeKind.Enum) return;

        var implicitCtor = sym.InstanceConstructors.FirstOrDefault(c => c.IsImplicitlyDeclared && c.Parameters.Length == 0);
        if (implicitCtor is null) return;

        string sig = CanId.SignatureOf(implicitCtor);   // ".ctor()"
        if (callables.ContainsKey(sig)) return;         // never overwrite a real ctor

        callables[sig] = new Callable
        {
            Id = canId.Member(typeId, sig),
            Kind = "constructor",
            Signature = sig,
            Span = null,                                 // implicit callables carry no span (keystone)
            IsImplicit = true,                           // §4.9 decision 10 (Java parity)
        };
    }

    private Callable BuildCallable(IMethodSymbol sym, BaseMethodDeclarationSyntax decl, Ctx ctx, string sig)
    {
        bool isIterator = decl.Body is not null && decl.Body.DescendantNodes().OfType<YieldStatementSyntax>().Any();
        bool isCtor = sym.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor;   // E3
        string id = canId.Member(ctx.TypeId, sig);
        return new Callable
        {
            Id = id,
            Kind = isCtor ? "constructor" : "method",
            Signature = sig,
            Span = ctx.Spans.From(decl),
            Parameters = sym.Parameters.Select(ToParameter).ToList() is { Count: > 0 } ps ? ps : null,
            ReturnType = isCtor ? null : CanId.DeclTypeName(sym.ReturnType),
            Modifiers = Modifiers(decl.Modifiers),
            Decorators = Attributes(decl.AttributeLists, ctx.Spans),   // E5
            IsAsync = sym.IsAsync,
            IsIterator = isIterator,
            DeclaredIn = ctx.DeclaredIn,
            Body = Body(id, BodyScopes(decl), ctx.File),
        };
    }

    // ---- fields / properties / events (D-props) ----

    private void AddProperty(PropertyDeclarationSyntax p, Ctx ctx,
        Dictionary<string, FieldNode> fields, Dictionary<string, Callable> callables)
    {
        if (ctx.Model.GetDeclaredSymbol(p) is not IPropertySymbol sym) return;

        // `=> expr` is a getter with a body, NOT an auto-property.
        bool isExpressionBodied = p.ExpressionBody is not null;
        bool isAuto = !isExpressionBodied
            && (p.AccessorList?.Accessors.All(a => a.Body is null && a.ExpressionBody is null) ?? false);

        fields[sym.Name] = new FieldNode
        {
            Id = canId.Member(ctx.TypeId, sym.Name),
            Kind = "property",
            Type = CanId.DeclTypeName(sym.Type),
            Modifiers = Modifiers(p.Modifiers),
            Span = ctx.Spans.From(p),
            IsAuto = isAuto,
            DeclaredIn = ctx.DeclaredIn,
        };
        if (isAuto) return;

        if (isExpressionBodied)
        {
            AddAccessor(sym.Name + "#get", p.ExpressionBody!, p.ExpressionBody!, CanId.DeclTypeName(sym.Type), ctx, callables);
            return;
        }
        foreach (var acc in p.AccessorList?.Accessors ?? default)
        {
            string? suffix = acc.Keyword.ValueText switch { "get" => "#get", "set" or "init" => "#set", _ => null };
            if (suffix is null) continue;
            AddAccessor(sym.Name + suffix, acc, (SyntaxNode?)acc.Body ?? acc.ExpressionBody,
                suffix == "#get" ? CanId.DeclTypeName(sym.Type) : "System.Void", ctx, callables);
        }
    }

    // R5 + §4.8: indexer accessors, keyed this[<param types>]#get / #set so overloads stay distinct.
    private void AddIndexer(IndexerDeclarationSyntax ix, Ctx ctx, Dictionary<string, Callable> callables)
    {
        if (ctx.Model.GetDeclaredSymbol(ix) is not IPropertySymbol sym) return;
        string stem = CanId.IndexerKey(sym);
        if (ix.ExpressionBody is not null)
        {
            AddAccessor(stem + "#get", ix.ExpressionBody, ix.ExpressionBody, CanId.DeclTypeName(sym.Type), ctx, callables);
            return;
        }
        foreach (var acc in ix.AccessorList?.Accessors ?? default)
        {
            string? suffix = acc.Keyword.ValueText switch { "get" => "#get", "set" or "init" => "#set", _ => null };
            if (suffix is null) continue;
            AddAccessor(stem + suffix, acc, (SyntaxNode?)acc.Body ?? acc.ExpressionBody,
                suffix == "#get" ? CanId.DeclTypeName(sym.Type) : "System.Void", ctx, callables);
        }
    }

    private void AddAccessor(string key, SyntaxNode spanNode, SyntaxNode? scope, string returnType,
        Ctx ctx, Dictionary<string, Callable> callables)
    {
        string id = canId.Member(ctx.TypeId, key);
        callables[key] = new Callable
        {
            Id = id,
            Kind = "method",
            Signature = key,
            Span = ctx.Spans.From(spanNode),
            ReturnType = returnType,
            DeclaredIn = ctx.DeclaredIn,
            Body = scope is null ? null : Body(id, new List<SyntaxNode> { scope }, ctx.File),
        };
    }

    private void AddEvent(EventDeclarationSyntax e, Ctx ctx, Dictionary<string, FieldNode> fields,
        Dictionary<string, Callable> callables)
    {
        if (ctx.Model.GetDeclaredSymbol(e) is not IEventSymbol sym) return;
        // §4.9 decision 13: custom add/remove bodies are callables Name#add / Name#remove.
        foreach (var acc in e.AccessorList?.Accessors ?? default)
        {
            string? suffix = acc.Keyword.ValueText switch { "add" => "#add", "remove" => "#remove", _ => null };
            if (suffix is null) continue;
            AddAccessor(sym.Name + suffix, acc, (SyntaxNode?)acc.Body ?? acc.ExpressionBody, "System.Void", ctx, callables);
        }
        fields[sym.Name] = new FieldNode
        {
            Id = canId.Member(ctx.TypeId, sym.Name),
            Kind = "event",
            Type = CanId.DeclTypeName(sym.Type),
            Modifiers = Modifiers(e.Modifiers),
            Span = ctx.Spans.From(e),
            DeclaredIn = ctx.DeclaredIn,
        };
    }

    // E1: field-like events — compiler-synthesized add/remove, so is_auto and no accessor callables.
    private void AddFieldLikeEvent(EventFieldDeclarationSyntax ef, Ctx ctx, Dictionary<string, FieldNode> fields)
    {
        foreach (var v in ef.Declaration.Variables)
        {
            if (ctx.Model.GetDeclaredSymbol(v) is not IEventSymbol sym) continue;
            fields[sym.Name] = new FieldNode
            {
                Id = canId.Member(ctx.TypeId, sym.Name),
                Kind = "event",
                Type = CanId.DeclTypeName(sym.Type),
                Modifiers = Modifiers(ef.Modifiers),
                Span = ctx.Spans.From(v),
                IsAuto = true,
                DeclaredIn = ctx.DeclaredIn,
            };
        }
    }

    private void AddPlainField(FieldDeclarationSyntax f, Ctx ctx, Dictionary<string, FieldNode> fields)
    {
        foreach (var v in f.Declaration.Variables)
        {
            if (ctx.Model.GetDeclaredSymbol(v) is not IFieldSymbol sym) continue;
            fields[sym.Name] = new FieldNode
            {
                Id = canId.Member(ctx.TypeId, sym.Name),
                Kind = "field",
                Type = CanId.DeclTypeName(sym.Type),
                Modifiers = Modifiers(f.Modifiers),
                Span = ctx.Spans.From(v),
                DeclaredIn = ctx.DeclaredIn,
            };
        }
    }

    // ---- call sites (L1 body: call nodes only, callee:null) ----

    /// <summary>
    /// The syntax scopes whose call sites belong to a method-like declaration, in source order:
    /// a constructor's `: base(..)`/`: this(..)` initializer (E6) first, then its block or arrow body.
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

    /// <summary>
    /// Collect a callable's call sites from <paramref name="scopes"/> (in <paramref name="file"/>) and
    /// record the scopes for L2. Keying is delegated to CallSiteKeyer.
    /// </summary>
    private Dictionary<string, BodyNode>? Body(string callableId, List<SyntaxNode> scopes, FileContext file)
    {
        if (scopes.Count == 0) return null;
        var result = new Dictionary<string, BodyNode>();
        foreach (var site in CallSiteKeyer.Walk(scopes, file.Model))
        {
            result[site.Key] = new BodyNode
            {
                Kind = "call",
                Span = file.Spans.From(site.Location),
                Callee = null,                           // the one refinement slot; backfilled at L2
                IsConstructorCall = site.IsConstructor,  // syntactic fact, known at L1
            };
        }
        if (result.Count == 0) return null;
        Scopes[callableId] = new BodyScope(scopes, file.Model);
        return result;
    }

    // ---- shared helpers ----

    private static Parameter ToParameter(IParameterSymbol p) => new()
    {
        Name = p.Name,
        Type = CanId.DeclTypeName(p.Type),
        IsVariadic = p.IsParams,
        RefKind = RefKindOf(p.RefKind),
    };

    private static Parameter ToParameter(ParameterSyntax p, SemanticModel model, SpanFactory spans)
    {
        var sym = model.GetDeclaredSymbol(p);
        return new Parameter
        {
            Name = p.Identifier.Text,
            Type = sym is not null ? CanId.DeclTypeName(sym.Type) : p.Type?.ToString() ?? "?",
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
            return new List<string> { CanId.TypeName(bt) };
        return null;
    }

    private static List<string>? InterfaceIds(INamedTypeSymbol sym) =>
        sym.Interfaces.Length > 0 ? sym.Interfaces.Select(i => CanId.TypeName(i)).ToList() : null;

    private static string ContentHash(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(bytes)[..16];
    }
}
