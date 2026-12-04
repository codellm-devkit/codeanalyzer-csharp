using System.Text;
using Cansharp.Core;
using Cansharp.Options;
using Cansharp.Schema;
using Xunit;

namespace Cansharp.Tests;

/// <summary>
/// Group D unit 2 (#6): spec v2-csharp-type-identity-containment.md §4.8–4.9 — overload-safe
/// signatures (ref kinds, parameterised indexer keys), typed is_implicit, primary constructors
/// (decision 19: the base call is a call node), &lt;init&gt;/&lt;clinit&gt; initializers (decision 20:
/// $N per extra partial file) and event #add/#remove accessors. Gate numbers refer to spec §7.
/// </summary>
public sealed class SignaturesAndSynthesizedCallablesTests : IDisposable
{
    private readonly string _dir;
    public SignaturesAndSynthesizedCallablesTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "cansharp-unit2-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(_dir, name), content);
    private AnalysisDocument Analyze(int level) =>
        new Analyzer("0.2.0").Analyze(new AnalysisOptions { Input = _dir, AnalysisLevel = level });
    private static TypeNode Type(AnalysisDocument d, string file, string key) => d.Application.SymbolTable[file].Types[key];
    private static string Slice(AnalysisDocument d, string file, Span s) =>
        Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(d.Application.SymbolTable[file].Source)[s.Bytes[0]..s.Bytes[1]]);

    [Fact]
    public void Gate10_ref_kinds_make_overloads_distinct()
    {
        Write("C.cs", """
            namespace N;
            public class C {
                public void M(int a) { }
                public void M(ref int a) { }
                public void All(ref int a, out int b, in int c, ref readonly int d) { b = 0; }
                public void Use() { int x = 0; M(x); M(ref x); }
            }
            """);
        var d = Analyze(2);
        var c = Type(d, "C.cs", "N.C").Callables!;
        Assert.Contains("M(System.Int32)", c.Keys);
        Assert.Contains("M(ref System.Int32)", c.Keys);
        Assert.Contains("All(ref System.Int32,out System.Int32,in System.Int32,ref readonly System.Int32)", c.Keys);
        var callees = c["Use()"].Body!.Values.Select(b => b.Callee).ToList();
        Assert.Equal(new[] { c["M(System.Int32)"].Id, c["M(ref System.Int32)"].Id }.OrderBy(x => x), callees.OrderBy(x => x));
    }

    [Fact]
    public void Gate10_overloaded_indexers_get_parameterised_keys()
    {
        Write("C.cs", """
            namespace N;
            public class Grid {
                static int Log() => 0;
                public int this[int i] { get { return Log(); } set { Log(); } }
                public int this[string k] => Log();
            }
            """);
        var c = Type(Analyze(2), "C.cs", "N.Grid").Callables!;
        Assert.Contains("this[System.Int32]#get", c.Keys);
        Assert.Contains("this[System.Int32]#set", c.Keys);
        Assert.Contains("this[System.String]#get", c.Keys);
        Assert.DoesNotContain("this[]#get", c.Keys);
        var log = c["Log()System.Int32"].Id;
        Assert.Equal(log, c["this[System.String]#get"].Body!.Values.Single().Callee);
    }

    [Fact]
    public void Implicit_callables_carry_typed_is_implicit()
    {
        Write("C.cs", "namespace N; public class C { }");
        var ctor = Type(Analyze(1), "C.cs", "N.C").Callables![".ctor()"];
        Assert.True(ctor.IsImplicit);
        Assert.Null(ctor.Modifiers);   // no more modifiers: ["implicit"]
        Assert.Null(ctor.Span);
    }

    [Fact]
    public void Gate11_primary_constructors_are_source_callables_and_resolve_internally()
    {
        Write("C.cs", """
            namespace N;
            public interface IRepo { }
            public class Repo : IRepo { }
            public class BaseSvc { public BaseSvc(string name) { } }
            public class Svc(IRepo repo, int n) : BaseSvc(n.ToString()) { public IRepo R => repo; }
            public record Point(int X, int Y);
            public readonly record struct Pair(int L, int R);
            public static class Use {
                public static object Go() => new Svc(new Repo(), 1);
                public static Point P() => new Point(1, 2);
                public static Pair Q() => new Pair(1, 2);
            }
            """);
        var d = Analyze(2);
        var svc = Type(d, "C.cs", "N.Svc");
        var ctor = svc.Callables![".ctor(N.IRepo,System.Int32)"];
        Assert.Equal("constructor", ctor.Kind);
        Assert.False(ctor.IsImplicit);
        Assert.Equal("(IRepo repo, int n)", Slice(d, "C.cs", ctor.Span!));
        Assert.DoesNotContain(".ctor()", svc.Callables!.Keys);   // no implicit ctor beside a primary one

        // decision 19: `: BaseSvc(n.ToString())` is a constructor call to BaseSvc..ctor(System.String)
        var baseCtor = Type(d, "C.cs", "N.BaseSvc").Callables![".ctor(System.String)"];
        var baseCall = ctor.Body!.Values.Single(b => b.IsConstructorCall);
        Assert.Equal(baseCtor.Id, baseCall.Callee);
        Assert.Equal("BaseSvc(n.ToString())", Slice(d, "C.cs", baseCall.Span));
        Assert.Contains(ctor.Body!.Values, b => b.Callee?.Contains("ToString") == true);

        var go = Type(d, "C.cs", "N.Use").Callables!;
        Assert.Contains(go["Go()System.Object"].Body!.Values, b => b.Callee == ctor.Id);
        Assert.Contains(d.Application.CallGraph!, e => e.Src == go["Go()System.Object"].Id && e.Dst == ctor.Id);
        var point = Type(d, "C.cs", "N.Point").Callables![".ctor(System.Int32,System.Int32)"];
        Assert.Equal(point.Id, go["P()N.Point"].Body!.Values.Single().Callee);
        var pair = Type(d, "C.cs", "N.Pair").Callables![".ctor(System.Int32,System.Int32)"];
        Assert.Equal(pair.Id, go["Q()N.Pair"].Body!.Values.Single().Callee);
        Assert.DoesNotContain(d.Application.ExternalSymbols?.Keys ?? Enumerable.Empty<string>(), k => k.Contains("/N/"));
    }

    [Fact]
    public void Gate11_initializer_calls_belong_to_clinit_and_init()
    {
        Write("C.cs", """
            using System.Collections.Generic;
            namespace N;
            public class C {
                static int Init() => 1;
                static int s = Init();
                const int K = 3;
                int i = Init() + 1;
                public List<int> L { get; } = Make();
                static List<int> Make() => new();
                int plain;
            }
            public class NoCalls { int x = 1; static int y = 2; }
            """);
        var d = Analyze(2);
        var c = Type(d, "C.cs", "N.C").Callables!;
        var init = c["Init()System.Int32"].Id;
        var clinit = c["<clinit>()"];
        Assert.Equal("initializer", clinit.Kind);
        Assert.True(clinit.IsImplicit);
        Assert.Null(clinit.Span);
        Assert.Equal(new[] { init }, clinit.Body!.Values.Select(b => b.Callee));
        Assert.Equal(new[] { init, c["Make()System.Collections.Generic.List<System.Int32>"].Id },
                     c["<init>()"].Body!.Values.Select(b => b.Callee));
        // no initializer callable when no initializer contains a call
        Assert.DoesNotContain(Type(d, "C.cs", "N.NoCalls").Callables?.Keys ?? Enumerable.Empty<string>(),
                              k => k.StartsWith("<"));
    }

    [Fact]
    public void Decision20_partial_initializers_in_other_files_get_dollar_N()
    {
        Write("Shop.cs", "namespace N; public partial class Shop { int a = Seed(); static int Seed() => 1; }");
        Write("Shop.Orders.cs", "namespace N; public partial class Shop { int b = Seed(); static int t = Seed(); }");
        var d = Analyze(2);
        // owner = Shop.Orders.cs (ordinal-first); parts order: Shop.Orders.cs (1), Shop.cs (2)
        var shop = Type(d, "Shop.Orders.cs", "N.Shop");
        var c = shop.Callables!;
        var seed = c["Seed()System.Int32"].Id;
        Assert.Null(c["<init>()"].DeclaredIn);
        Assert.Equal(new[] { seed }, c["<init>()"].Body!.Values.Select(b => b.Callee));
        Assert.Equal(new[] { seed }, c["<clinit>()"].Body!.Values.Select(b => b.Callee));
        var other = c["<init>$2()"];
        Assert.Equal("Shop.cs", other.DeclaredIn);
        Assert.Equal(new[] { seed }, other.Body!.Values.Select(b => b.Callee));
        Assert.Equal("Seed()", Slice(d, "Shop.cs", other.Body!.Values.Single().Span));
        Assert.DoesNotContain("<clinit>$2()", c.Keys);   // Shop.cs has no static initializer
    }

    [Fact]
    public void Gate11_custom_event_accessors_are_callables()
    {
        Write("C.cs", """
            using System;
            namespace N;
            public class C {
                static void Log(string s) { }
                EventHandler? _h;
                public event EventHandler Resized { add { _h += value; Log("add"); } remove { Log("remove"); } }
                public event EventHandler? Plain;
            }
            """);
        var d = Analyze(2);
        var c = Type(d, "C.cs", "N.C").Callables!;
        var log = c["Log(System.String)"].Id;
        Assert.Equal("method", c["Resized#add"].Kind);
        Assert.Equal(new[] { log }, c["Resized#add"].Body!.Values.Select(b => b.Callee));
        Assert.Equal(new[] { log }, c["Resized#remove"].Body!.Values.Select(b => b.Callee));
        Assert.DoesNotContain("Plain#add", c.Keys);   // field-like: compiler-synthesized, no callable
    }

    [Fact]
    public void L1_is_still_a_subset_of_L2_with_the_new_callables()
    {
        Write("C.cs", """
            namespace N;
            public class B { public B(int i) { } }
            public class D(int x) : B(x) { static int s = S(); static int S() => 1; public int this[ref int i] => i; }
            """);
        IEnumerable<Callable> All(AnalysisDocument d) =>
            d.Application.SymbolTable.Values.SelectMany(m => m.Types.Values).SelectMany(t => t.Callables?.Values ?? Enumerable.Empty<Callable>());
        var l1 = All(Analyze(1)).ToDictionary(c => c.Id, c => c.Body?.Keys.OrderBy(k => k).ToList() ?? new());
        var l2 = All(Analyze(2)).ToDictionary(c => c.Id, c => c.Body?.Keys.OrderBy(k => k).ToList() ?? new());
        Assert.Equal(l1.Keys.OrderBy(k => k), l2.Keys.OrderBy(k => k));
        foreach (var (id, keys) in l1) Assert.Equal(keys, l2[id]);
    }
}
