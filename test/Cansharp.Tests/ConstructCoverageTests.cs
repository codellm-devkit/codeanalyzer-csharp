using Cansharp.Core;
using Cansharp.Options;
using Cansharp.Schema;
using Xunit;

namespace Cansharp.Tests;

/// <summary>
/// Construct-coverage fixes surfaced by scripts/eval_e2e.sh (fixtures/Constructs.E2E/probes.json).
/// Each is contract-neutral: it emits node kinds / fields / ids the v2 schema already defines.
///   E1 field-like events (`event T X;`) become kind:event fields
///   E2 enums carry no synthetic implicit .ctor()
///   E3 a static constructor is kind:constructor
///   E4 nameof(x) is not a call node
///   E5 method attributes land in callable.decorators
///   E6 `: base(..)` / `: this(..)` initializers are call nodes resolving to the chained ctor
///   E7 operators, conversion operators and finalizers are callables whose bodies are walked
/// </summary>
public sealed class ConstructCoverageTests : IDisposable
{
    private readonly string _dir;
    public ConstructCoverageTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "cansharp-constructs-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(_dir, name), content);
    private AnalysisDocument Analyze(int level) =>
        new Analyzer("0.2.0").Analyze(new AnalysisOptions { Input = _dir, AnalysisLevel = level });

    private static TypeNode Type(AnalysisDocument d, string key) =>
        d.Application.SymbolTable.Values.SelectMany(m => m.Types).Single(kv => kv.Key == key).Value;
    private static IEnumerable<Callable> AllCallables(AnalysisDocument d) =>
        d.Application.SymbolTable.Values.SelectMany(m => m.Types.Values)
            .SelectMany(t => t.Callables?.Values ?? Enumerable.Empty<Callable>());

    [Fact]
    public void E1_field_like_event_is_an_event_field()
    {
        Write("C.cs", """
            using System;
            public class C {
                public event EventHandler? Changed, Closed;
                public static event Action Tick;
            }
            """);
        var t = Type(Analyze(1), "C");
        Assert.Equal("event", t.Fields!["Changed"].Kind);
        Assert.Equal("event", t.Fields!["Closed"].Kind);
        Assert.Equal("event", t.Fields!["Tick"].Kind);
        Assert.True(t.Fields!["Changed"].IsAuto);   // compiler-synthesized add/remove
        Assert.EndsWith("/C/Changed", t.Fields!["Changed"].Id);
    }

    [Fact]
    public void E2_enum_has_no_implicit_constructor()
    {
        Write("C.cs", "public enum Color { Red, Green }");
        var t = Type(Analyze(1), "Color");
        Assert.True(t.Callables is null || !t.Callables.ContainsKey(".ctor()"));
    }

    [Fact]
    public void E3_static_constructor_is_kind_constructor()
    {
        Write("C.cs", "public class C { static int s; static C() { s = 1; } }");
        var c = Type(Analyze(1), "C").Callables![".cctor()"];
        Assert.Equal("constructor", c.Kind);
    }

    [Fact]
    public void E4_nameof_is_not_a_call()
    {
        Write("C.cs", """
            public class C {
                public string M() => nameof(M) + nameof(System.String) + N();
                public string N() => "";
            }
            """);
        var d = Analyze(2);
        var m = Type(d, "C").Callables!.Single(kv => kv.Key.StartsWith("M(")).Value;
        Assert.Single(m.Body!);                                   // only N()
        Assert.All(m.Body!.Values, b => Assert.NotNull(b.Callee));
    }

    [Fact]
    public void E4_a_user_method_named_nameof_is_still_a_call()
    {
        Write("C.cs", """
            public class C {
                static string nameof(int x) => "";
                public string M() => nameof(1);
            }
            """);
        var m = Type(Analyze(2), "C").Callables!.Single(kv => kv.Key.StartsWith("M(")).Value;
        Assert.Single(m.Body!);
        Assert.NotNull(m.Body!.Values.Single().Callee);
    }

    [Fact]
    public void E5_method_attributes_are_decorators()
    {
        Write("C.cs", """
            using System;
            public class C {
                [Obsolete("old"), CLSCompliant(false)]
                public void M() { }
                [Obsolete] public C() { }
            }
            """);
        var t = Type(Analyze(1), "C");
        var m = t.Callables!["M()"];
        Assert.Equal(new[] { "Obsolete", "CLSCompliant" }, m.Decorators!.Select(x => x.Name));
        Assert.Equal(new[] { "\"old\"" }, m.Decorators![0].Args!);
        Assert.Equal("Obsolete", t.Callables![".ctor()"].Decorators!.Single().Name);
    }

    [Fact]
    public void E6_constructor_initializers_are_constructor_calls()
    {
        Write("C.cs", """
            public class B { public B(string s) { } }
            public class C : B {
                public C(int x) : base(x.ToString()) { }
                public C() : this(1) { }
            }
            """);
        var d = Analyze(2);
        var c = Type(d, "C").Callables!;
        var bCtor = Type(d, "B").Callables![".ctor(System.String)"];

        var baseCall = c[".ctor(System.Int32)"].Body!.Values.Single(b => b.IsConstructorCall);
        Assert.Equal(bCtor.Id, baseCall.Callee);
        Assert.Contains(c[".ctor(System.Int32)"].Body!.Values, b => b.Callee?.Contains("ToString") == true);

        var thisCall = c[".ctor()"].Body!.Values.Single();
        Assert.True(thisCall.IsConstructorCall);
        Assert.Equal(c[".ctor(System.Int32)"].Id, thisCall.Callee);

        Assert.Contains(d.Application.CallGraph!, e => e.Src == c[".ctor()"].Id && e.Dst == c[".ctor(System.Int32)"].Id);
    }

    [Fact]
    public void E7_operators_conversions_and_finalizers_are_callables()
    {
        Write("C.cs", """
            public class V {
                int x;
                static int Log() => 0;
                public static V operator +(V a, V b) { Log(); return a; }
                public static implicit operator int(V v) => Log();
                ~V() { Log(); }
            }
            """);
        var d = Analyze(2);
        var cs = Type(d, "V").Callables!;
        var log = cs["Log()System.Int32"];
        foreach (var sig in new[] { "op_Addition(V,V)V", "op_Implicit(V)System.Int32", "Finalize()" })
        {
            Assert.True(cs.ContainsKey(sig), $"missing {sig}; have {string.Join(", ", cs.Keys)}");
            Assert.Equal("method", cs[sig].Kind);
            Assert.Equal(log.Id, cs[sig].Body!.Values.Single().Callee);
        }
    }

    [Fact]
    public void L1_is_still_a_subset_of_L2_with_the_new_sites()
    {
        Write("C.cs", """
            public class B { public B(int i) { } }
            public class C : B {
                public C() : base(nameof(C).Length) { }
                public static C operator -(C a) => new C();
                ~C() { }
            }
            """);
        var l1 = AllCallables(Analyze(1)).ToDictionary(c => c.Id, c => c.Body?.Keys.OrderBy(k => k).ToList() ?? new());
        var l2 = AllCallables(Analyze(2)).ToDictionary(c => c.Id, c => c.Body?.Keys.OrderBy(k => k).ToList() ?? new());
        Assert.Equal(l1.Keys.OrderBy(k => k), l2.Keys.OrderBy(k => k));
        foreach (var (id, keys) in l1) Assert.Equal(keys, l2[id]);
    }
}
