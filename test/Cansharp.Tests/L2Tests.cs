using Cansharp.Core;
using Cansharp.Options;
using Cansharp.Schema;
using Xunit;

namespace Cansharp.Tests;

/// <summary>
/// L2 call-graph gate (codeanalyzer-backend references/level-2-call-graph.md + the locked
/// D-L2-* decisions). Covers: callee backfill, a NAMED expected internal edge, @external leaf
/// nodes, virtual/interface markers, delegate/dynamic non-resolution, constructor calls, edge
/// weight, no-dangling-endpoints, prov non-empty, and the L1 ⊆ L2 superset.
/// </summary>
public sealed class L2Tests : IDisposable
{
    private readonly string _dir;

    public L2Tests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "cansharp-l2-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(_dir, name), content);

    private AnalysisDocument Analyze(int level) =>
        new Analyzer("0.2.0").Analyze(new AnalysisOptions { Input = _dir, AnalysisLevel = level });

    private static IEnumerable<BodyNode> AllCalls(AnalysisDocument d) =>
        d.Application.SymbolTable.Values
            .SelectMany(m => m.Types.Values)
            .SelectMany(t => t.Callables?.Values ?? Enumerable.Empty<Callable>())
            .SelectMany(c => c.Body?.Values ?? Enumerable.Empty<BodyNode>())
            .Where(b => b.Kind == "call");

    private static IEnumerable<string> AllCallableIds(AnalysisDocument d) =>
        d.Application.SymbolTable.Values
            .SelectMany(m => m.Types.Values)
            .SelectMany(t => t.Callables?.Values ?? Enumerable.Empty<Callable>())
            .Select(c => c.Id);

    [Fact]
    public void Max_level_is_2_and_implies_L1()
    {
        Write("A.cs", "public class A { int X() => 1; int Y() { return X(); } }");
        var d = Analyze(2);
        Assert.Equal(2, d.MaxLevel);
        Assert.NotEmpty(d.Application.SymbolTable); // the L1 tree is still there (implies -a 1)
    }

    [Fact]
    public void Named_internal_edge_is_present_with_backfilled_callee()
    {
        // Y() calls X(): the exact (src,dst) pair must be in call_graph, and Y's call node's
        // callee must be backfilled to X's id. Not merely "graph non-empty".
        Write("A.cs", "public class A { int X() => 1; int Y() { return X(); } }");
        var d = Analyze(2);

        var type = d.Application.SymbolTable["A.cs"].Types["A"];
        var x = type.Callables!.Values.Single(c => c.Signature.StartsWith("X("));
        var y = type.Callables!.Values.Single(c => c.Signature.StartsWith("Y("));

        Assert.NotNull(d.Application.CallGraph);
        Assert.Contains(d.Application.CallGraph!, e => e.Src == y.Id && e.Dst == x.Id);

        var callToX = y.Body!.Values.Single(b => b.Kind == "call");
        Assert.Equal(x.Id, callToX.Callee);
    }

    [Fact]
    public void Edges_carry_non_empty_roslyn_prov_and_no_dangling_endpoints()
    {
        Write("Program.cs", """
            using System;
            public class A {
                void Run() { Helper(); Helper(); }
                void Helper() { Console.WriteLine("x"); }
            }
            """);
        var d = Analyze(2);
        var callableIds = AllCallableIds(d).ToHashSet();
        var externalIds = (d.Application.ExternalSymbols ?? new()).Keys.ToHashSet();

        Assert.NotNull(d.Application.CallGraph);
        foreach (var e in d.Application.CallGraph!)
        {
            Assert.NotEmpty(e.Prov);
            Assert.Equal("roslyn", e.Prov[0]);
            Assert.True(callableIds.Contains(e.Src), $"dangling src: {e.Src}");
            Assert.True(callableIds.Contains(e.Dst) || externalIds.Contains(e.Dst),
                $"dangling dst: {e.Dst}");
        }
    }

    [Fact]
    public void Edge_weight_accumulates_per_caller_callee_pair()
    {
        // Run() calls Helper() twice → ONE edge, weight 2 (D-L2-weight).
        Write("A.cs", """
            public class A {
                void Run() { Helper(); Helper(); }
                void Helper() { }
            }
            """);
        var d = Analyze(2);
        var a = d.Application.SymbolTable["A.cs"].Types["A"];
        var run = a.Callables!.Values.Single(c => c.Signature.StartsWith("Run("));
        var helper = a.Callables!.Values.Single(c => c.Signature.StartsWith("Helper("));

        var edge = Assert.Single(d.Application.CallGraph!, e => e.Src == run.Id && e.Dst == helper.Id);
        Assert.Equal(2, edge.Weight);
    }

    [Fact]
    public void External_bcl_call_is_an_external_leaf_node()
    {
        // Console.WriteLine is a BCL call → callee is an @external id, recorded under external_symbols.
        Write("Program.cs", """
            using System;
            public class A { void M() { Console.WriteLine("hi"); } }
            """);
        var d = Analyze(2);
        Assert.NotNull(d.Application.ExternalSymbols);
        Assert.Contains(d.Application.ExternalSymbols!.Keys, id => id.Contains("/@external/"));

        var call = AllCalls(d).Single(b => b.Callee is not null && b.Callee.Contains("/@external/"));
        Assert.True(d.Application.ExternalSymbols!.ContainsKey(call.Callee!));
        Assert.Equal("WriteLine", d.Application.ExternalSymbols![call.Callee!].Name);
    }

    [Fact]
    public void External_id_is_language_neutral_no_csharp_segment()
    {
        Write("Program.cs", """
            using System;
            public class A { void M() { Console.WriteLine("hi"); } }
            """);
        var d = Analyze(2);
        var extId = d.Application.ExternalSymbols!.Keys.First();
        // @external sits on the app root WITHOUT the csharp language token.
        Assert.Contains("/@external/", extId);
        Assert.DoesNotContain("/csharp/@external/", extId);
    }

    [Fact]
    public void Interface_call_is_marked_virtual_and_binds_declared_member()
    {
        // greeter.Greet() through IGreeter: callee = the interface method (declared binding),
        // is_virtual true (D-L2-dispatch). No CHA fan-out at L2.
        Write("A.cs", """
            public interface IGreeter { string Greet(string n); }
            public class Greeter : IGreeter { public string Greet(string n) => n; }
            public class Caller {
                string Use(IGreeter g) => g.Greet("x");
            }
            """);
        var d = Analyze(2);
        var caller = d.Application.SymbolTable["A.cs"].Types["Caller"];
        var use = caller.Callables!.Values.Single(c => c.Signature.StartsWith("Use("));
        var call = use.Body!.Values.Single(b => b.Kind == "call");

        Assert.True(call.IsVirtual);
        Assert.NotNull(call.Callee);
        Assert.Contains("IGreeter", call.Callee!);        // declared member, not the concrete override
        Assert.Equal("IGreeter", call.ReceiverType);
    }

    [Fact]
    public void Delegate_invocation_is_dynamic_with_null_callee_and_no_edge()
    {
        // Invoking a Func<T> variable: callee null + is_dynamic, NO call_graph edge (D-L2-indirect).
        Write("A.cs", """
            using System;
            public class A {
                int Run(Func<int> f) { return f(); }
            }
            """);
        var d = Analyze(2);
        var run = d.Application.SymbolTable["A.cs"].Types["A"].Callables!
            .Values.Single(c => c.Signature.StartsWith("Run("));
        var call = run.Body!.Values.Single(b => b.Kind == "call");

        Assert.Null(call.Callee);
        Assert.True(call.IsDynamic);
        // No edge whose src is Run and whose dst is unresolved.
        Assert.DoesNotContain(d.Application.CallGraph ?? new(), e => e.Src == run.Id);
    }

    [Fact]
    public void Constructor_call_is_recorded_and_resolved()
    {
        // new Dep() → a call node, is_constructor_call true, callee = Dep's constructor id, edge emitted.
        Write("A.cs", """
            public class Dep { public Dep() { } }
            public class A { Dep Make() { return new Dep(); } }
            """);
        var d = Analyze(2);
        var type = d.Application.SymbolTable["A.cs"].Types;
        var make = type["A"].Callables!.Values.Single(c => c.Signature.StartsWith("Make("));
        var ctorCall = make.Body!.Values.Single(b => b.IsConstructorCall);

        Assert.NotNull(ctorCall.Callee);
        Assert.Contains("Dep", ctorCall.Callee!);
        // The constructor is an in-project callable → an internal edge, not external.
        Assert.Contains(d.Application.CallGraph!, e => e.Src == make.Id && e.Dst == ctorCall.Callee);
    }

    [Fact]
    public void Implicit_default_constructor_resolves_internally_not_external()
    {
        // D-L2-implicit-ctor: a type with no declared ctor still gets an implicit `.ctor()` callable
        // at L1, so `new Dep()` resolves to the IN-PROJECT id, never @external. Enterprise DI depends
        // on this (containers instantiate via parameterless constructors).
        Write("A.cs", """
            public class Dep { }                       // no explicit constructor
            public class A { Dep Make() => new Dep(); }
            """);
        var d = Analyze(2);
        var type = d.Application.SymbolTable["A.cs"].Types;

        // The implicit ctor is present as a span-less callable with typed is_implicit (decision 10).
        var dep = type["Dep"];
        Assert.Contains(".ctor()", dep.Callables!.Keys);
        var ctor = dep.Callables![".ctor()"];
        Assert.Null(ctor.Span);
        Assert.True(ctor.IsImplicit);
        Assert.Null(ctor.Modifiers);

        // new Dep() resolves to that in-project id, not an @external leaf.
        var make = type["A"].Callables!.Values.Single(c => c.Signature.StartsWith("Make("));
        var ctorCall = make.Body!.Values.Single(b => b.IsConstructorCall);
        Assert.Equal(ctor.Id, ctorCall.Callee);
        Assert.DoesNotContain("/@external/", ctorCall.Callee!);
    }

    [Fact]
    public void Extension_method_resolves_to_static_target()
    {
        Write("A.cs", """
            public static class Ext { public static int Twice(this int x) => x * 2; }
            public class A { int M() { return 3.Twice(); } }
            """);
        var d = Analyze(2);
        var m = d.Application.SymbolTable["A.cs"].Types["A"].Callables!
            .Values.Single(c => c.Signature.StartsWith("M("));
        var call = m.Body!.Values.Single(b => b.Kind == "call");

        Assert.NotNull(call.Callee);
        Assert.Contains("Ext", call.Callee!);       // the static target, not an instance method
    }

    [Fact]
    public void L1_subset_of_L2_only_callee_and_context_change()
    {
        // The L1 ⊆ L2 superset gate: every L1 callable id and call-node key is present at L2,
        // unchanged except the sanctioned callee backfill + added context (receiver_type, flags).
        Write("A.cs", """
            using System;
            public class A {
                int X() => 1;
                int Y() { Console.WriteLine("y"); return X(); }
            }
            """);
        var l1 = Analyze(1);
        var l2 = Analyze(2);

        // Same callable ids.
        Assert.Equal(AllCallableIds(l1).OrderBy(x => x), AllCallableIds(l2).OrderBy(x => x));

        // Same body-node keys per callable; callee is null at L1, non-null-or-same at L2.
        var l1Y = l1.Application.SymbolTable["A.cs"].Types["A"].Callables!
            .Values.Single(c => c.Signature.StartsWith("Y("));
        var l2Y = l2.Application.SymbolTable["A.cs"].Types["A"].Callables!
            .Values.Single(c => c.Signature.StartsWith("Y("));
        Assert.Equal(l1Y.Body!.Keys.OrderBy(k => k), l2Y.Body!.Keys.OrderBy(k => k));
        Assert.All(l1Y.Body!.Values, b => Assert.Null(b.Callee));   // L1: all null
        Assert.Contains(l2Y.Body!.Values, b => b.Callee is not null); // L2: at least one backfilled
    }

    [Fact]
    public void L1_run_emits_no_call_graph()
    {
        // call_graph is an L2 fact; -a 1 must not carry it.
        Write("A.cs", "public class A { int X() => 1; int Y() { return X(); } }");
        var d = Analyze(1);
        Assert.Null(d.Application.CallGraph);
        Assert.Null(d.Application.ExternalSymbols);
    }

    [Fact]
    public void ImplicitUsings_enabled_project_binds_types_from_implicit_namespaces()
    {
        // Bug 3: a project with <ImplicitUsings>enable> relies on the SDK-injected
        // `global using System.Threading.Tasks;` (etc.) that lives in a build-generated
        // GlobalUsings.g.cs the analyzer never parses. Without honoring it, `Task` is unbound,
        // the method body fails to bind, and the internal call to Helper() stays callee:null.
        // Here Worker() references Task with NO explicit using — resolution of the Helper() call
        // proves the implicit using was applied.
        Write("Svc.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        Write("Worker.cs", """
            public class Worker {
                Task Helper() => Task.CompletedTask;
                Task Run() { return Helper(); }
            }
            """);
        var d = Analyze(2);

        var type = d.Application.SymbolTable["Worker.cs"].Types["Worker"];
        var helper = type.Callables!.Values.Single(c => c.Signature.StartsWith("Helper("));
        var run = type.Callables!.Values.Single(c => c.Signature.StartsWith("Run("));

        var callToHelper = run.Body!.Values.Single(b => b.Kind == "call");
        Assert.Equal(helper.Id, callToHelper.Callee); // resolves only if `Task` bound via implicit using
    }
}
