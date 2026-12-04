using Cansharp.Core;
using Cansharp.Emit.Neo4j;
using Cansharp.Options;
using Cansharp.Schema;
using Xunit;

namespace Cansharp.Tests;

/// <summary>
/// Group D unit 1 (#3): spec v2-csharp-type-identity-containment.md §§4.2, 4.3, 4.5, 4.7 —
/// namespace-qualified type keys, recursive nested containment, nested CS_DECLARES, and cross-file
/// partial types as one node with parts / declared_in. Gate numbers refer to spec §7.
/// </summary>
public sealed class TypeIdentityV3Tests : IDisposable
{
    private readonly string _dir;
    public TypeIdentityV3Tests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "cansharp-typeid-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(_dir, name), content);
    private AnalysisDocument Analyze(int level) =>
        new Analyzer("0.2.0").Analyze(new AnalysisOptions { Input = _dir, AnalysisLevel = level });

    /// <summary>Every type node with its containment parent id, recursively.</summary>
    private static List<(TypeNode type, string parent)> AllTypes(AnalysisDocument d)
    {
        var acc = new List<(TypeNode, string)>();
        void Walk(Dictionary<string, TypeNode>? types, string parent)
        {
            foreach (var t in (types ?? new()).Values) { acc.Add((t, parent)); Walk(t.Types, t.Id); }
        }
        foreach (var m in d.Application.SymbolTable.Values) Walk(m.Types, m.Id);
        return acc;
    }
    private static IEnumerable<Callable> AllCallables(AnalysisDocument d) =>
        AllTypes(d).SelectMany(x => x.type.Callables?.Values ?? Enumerable.Empty<Callable>());

    [Fact]
    public void Gate1_namespaces_separate_same_named_types()
    {
        Write("C.cs", """
            namespace A { public class C { public int M() => 1; } }
            namespace B { public class C { public int M() => 2; public int N() => new A.C().M() + M(); } }
            """);
        var d = Analyze(2);
        var types = d.Application.SymbolTable["C.cs"].Types;
        Assert.Equal(new[] { "A.C", "B.C" }, types.Keys.OrderBy(k => k));
        var am = types["A.C"].Callables!["M()System.Int32"];
        var bm = types["B.C"].Callables!["M()System.Int32"];
        Assert.NotEqual(am.Id, bm.Id);
        Assert.EndsWith("/C.cs/A.C/M()System.Int32", am.Id);
        var n = types["B.C"].Callables!["N()System.Int32"];
        var callees = n.Body!.Values.Select(b => b.Callee).ToHashSet();
        Assert.Contains(am.Id, callees);
        Assert.Contains(bm.Id, callees);
    }

    [Fact]
    public void Gate1_global_namespace_and_generic_arity()
    {
        Write("C.cs", """
            public class G { }
            namespace A { public class Box<T> { public T V() => default!; } }
            """);
        var types = Analyze(1).Application.SymbolTable["C.cs"].Types;
        Assert.Contains("G", types.Keys);
        Assert.Contains("A.Box`1", types.Keys);
        Assert.EndsWith("/C.cs/A.Box%601", types["A.Box`1"].Id);  // components use the canonical encoder
        Assert.DoesNotContain(types.Keys, k => k.StartsWith("global::"));
    }

    [Fact]
    public void Gate2_same_file_partials_merge_by_symbol_not_name()
    {
        Write("C.cs", """
            namespace A { public partial class C { public int X() => Y(); } }
            namespace A { public partial class C { public int Y() => 1; } }
            namespace B { public partial class C { public int Z() => 0; } }
            """);
        var types = Analyze(2).Application.SymbolTable["C.cs"].Types;
        Assert.Equal(new[] { "X()System.Int32", "Y()System.Int32", ".ctor()" }.OrderBy(x => x),
                     types["A.C"].Callables!.Keys.OrderBy(x => x));
        Assert.Equal(new[] { "Z()System.Int32", ".ctor()" }.OrderBy(x => x),
                     types["B.C"].Callables!.Keys.OrderBy(x => x));
        var y = types["A.C"].Callables!["Y()System.Int32"];
        Assert.Equal(y.Id, types["A.C"].Callables!["X()System.Int32"].Body!.Values.Single().Callee);
    }

    [Fact]
    public void Gate3_nested_types_live_only_under_their_enclosing_type()
    {
        Write("C.cs", """
            namespace A {
              public class Outer {
                public class Inner {
                  public class Deep<T> { public void P() { } }
                  public delegate void D();
                }
              }
            }
            """);
        var d = Analyze(1);
        var module = d.Application.SymbolTable["C.cs"];
        Assert.Equal(new[] { "A.Outer" }, module.Types.Keys);
        var outer = module.Types["A.Outer"];
        var inner = outer.Types!["Inner"];
        Assert.EndsWith("/C.cs/A.Outer/Inner", inner.Id);
        Assert.Equal(new[] { "D", "Deep`1" }, inner.Types!.Keys.OrderBy(k => k));
        Assert.Equal("delegate", inner.Types!["D"].Kind);
        Assert.EndsWith("/A.Outer/Inner/Deep%601", inner.Types!["Deep`1"].Id);
        Assert.EndsWith("/A.Outer/Inner/Deep%601/P()", inner.Types!["Deep`1"].Callables!["P()"].Id);
        // single parent: no nested type is also a module-level entry
        Assert.Equal(AllTypes(d).Count, AllTypes(d).Select(x => x.type.Id).Distinct().Count());
    }

    [Fact]
    public void Gate4_calls_into_and_out_of_nested_types_resolve_internally()
    {
        Write("C.cs", """
            namespace A {
              public class Outer {
                public static int Top() => 1;
                public int Use() => new Inner().Ping();
                public class Inner { public int Ping() => Outer.Top(); }
              }
            }
            """);
        var d = Analyze(2);
        var outer = d.Application.SymbolTable["C.cs"].Types["A.Outer"];
        var ping = outer.Types!["Inner"].Callables!["Ping()System.Int32"];
        var top = outer.Callables!["Top()System.Int32"];
        Assert.Contains(outer.Callables!["Use()System.Int32"].Body!.Values, b => b.Callee == ping.Id);
        Assert.Equal(top.Id, ping.Body!.Values.Single().Callee);
        Assert.Null(d.Application.ExternalSymbols);   // nothing from this app leaks to @external
    }

    [Fact]
    public void Gate5_projection_declares_nested_types_from_their_enclosing_type()
    {
        Write("C.cs", "namespace A { public class Outer { public class Inner { } } }");
        var d = Analyze(1);
        var cypher = Neo4jProjector.ProjectCypher(d);
        var outer = d.Application.SymbolTable["C.cs"].Types["A.Outer"];
        var inner = outer.Types!["Inner"];
        var module = d.Application.SymbolTable["C.cs"];
        Assert.Contains($"MERGE (t:CsNode:Type {{id: '{inner.Id}'", cypher);
        Assert.Contains($"(p:Type {{id: '{outer.Id}'}}), (t:Type {{id: '{inner.Id}'}}) MERGE (p)-[:CS_DECLARES]->(t)", cypher);
        Assert.DoesNotContain($"(m:Module {{id: '{module.Id}'}}), (t:Type {{id: '{inner.Id}'}})", cypher);
    }

    [Fact]
    public void Gate9_cross_file_partial_is_one_node_with_parts_and_declared_in()
    {
        Write("Shop.cs", "namespace A { public partial class Shop { public int Place() => Total(); } }");
        Write("Shop.Orders.cs", """
            namespace A {
              public partial class Shop {
                public int Total() => Place();
                public int count;
                public class Line { }
              }
            }
            """);
        var d = Analyze(2);
        var st = d.Application.SymbolTable;
        // owner: ordinal-first hand-written file ("Shop.Orders.cs" < "Shop.cs" ordinally)
        Assert.Empty(st["Shop.cs"].Types);
        var shop = st["Shop.Orders.cs"].Types["A.Shop"];
        Assert.Equal(new[] { "Shop.Orders.cs", "Shop.cs" }, shop.Parts!.Select(p => p.File));
        var place = shop.Callables!["Place()System.Int32"];
        var total = shop.Callables!["Total()System.Int32"];
        Assert.Equal("Shop.cs", place.DeclaredIn);
        Assert.Null(total.DeclaredIn);
        Assert.Null(shop.Fields!["count"].DeclaredIn);
        Assert.StartsWith(st["Shop.Orders.cs"].Id + "/A.Shop/", place.Id);
        Assert.Single(shop.Callables!.Keys, k => k == ".ctor()");
        // declared_in spans index the declaring file's source
        var src = System.Text.Encoding.UTF8.GetBytes(st["Shop.cs"].Source);
        var text = System.Text.Encoding.UTF8.GetString(src[place.Span!.Bytes[0]..place.Span.Bytes[1]]);
        Assert.StartsWith("public int Place()", text);
        // calls both ways resolve internally
        Assert.Equal(total.Id, place.Body!.Values.Single().Callee);
        Assert.Equal(place.Id, total.Body!.Values.Single().Callee);
        Assert.Contains(d.Application.CallGraph!, e => e.Src == place.Id && e.Dst == total.Id);
    }

    [Fact]
    public void Gate9_generated_partial_half_does_not_own_the_type()
    {
        Write("A.g.cs", "namespace A { public partial class Form { public void InitializeComponent() { } } }");
        Write("Form.cs", "namespace A { public partial class Form { public void Load() => InitializeComponent(); } }");
        var d = Analyze(2);
        Assert.Empty(d.Application.SymbolTable["A.g.cs"].Types);
        var form = d.Application.SymbolTable["Form.cs"].Types["A.Form"];
        Assert.Equal("A.g.cs", form.Callables!["InitializeComponent()"].DeclaredIn);
    }

    [Fact]
    public void Gate9_L1_is_still_a_subset_of_L2()
    {
        Write("Shop.cs", "namespace A { public partial class Shop { public int P() => Q(); public class N { int R() => 1; } } }");
        Write("Shop.Q.cs", "namespace A { public partial class Shop { public int Q() => P(); } }");
        var l1 = AllCallables(Analyze(1)).ToDictionary(c => c.Id, c => c.Body?.Keys.OrderBy(k => k).ToList() ?? new());
        var l2 = AllCallables(Analyze(2)).ToDictionary(c => c.Id, c => c.Body?.Keys.OrderBy(k => k).ToList() ?? new());
        Assert.Equal(l1.Keys.OrderBy(k => k), l2.Keys.OrderBy(k => k));
        foreach (var (id, keys) in l1) Assert.Equal(keys, l2[id]);
    }

    [Fact]
    public void Gate9_top_level_statements_join_a_declared_partial_Program()
    {
        Write("Program.cs", "System.Console.WriteLine(Helper());");
        Write("Program.Testing.cs", "public partial class Program { static int Helper() => 1; }");
        var d = Analyze(2);
        var st = d.Application.SymbolTable;
        // one Program node (owner: ordinal-first file "Program.Testing.cs"), holding <Main>$
        Assert.Empty(st["Program.cs"].Types);
        var program = st["Program.Testing.cs"].Types["Program"];
        var main = program.Callables!["<Main>$(System.String[])System.Void"];
        Assert.Equal("Program.cs", main.DeclaredIn);
        var helper = program.Callables!["Helper()System.Int32"];
        Assert.Contains(main.Body!.Values, b => b.Callee == helper.Id);
    }

    [Fact]
    public void Duplicate_non_partial_declarations_stay_per_file()
    {
        // Platform folders (MAUI iOS/MacCatalyst) declare the same non-partial class; without
        // MSBuild conditions both compile. They are NOT a partial type: keep one node per file.
        Directory.CreateDirectory(Path.Combine(_dir, "ios"));
        Directory.CreateDirectory(Path.Combine(_dir, "mac"));
        Write("ios/AppDelegate.cs", "namespace A { class AppDelegate { int M() => X(); int X() => 1; class N { } } }");
        Write("mac/AppDelegate.cs", "namespace A { class AppDelegate { int M() => X(); int X() => 2; class N { } } }");
        var d = Analyze(2);
        var st = d.Application.SymbolTable;
        foreach (var fk in new[] { "ios/AppDelegate.cs", "mac/AppDelegate.cs" })
        {
            var t = st[fk].Types["A.AppDelegate"];
            Assert.Null(t.Parts);
            Assert.StartsWith(st[fk].Id + "/", t.Id);
            var m = t.Callables!["M()System.Int32"];
            Assert.Null(m.DeclaredIn);
            // The call node survives in each file. Roslyn binds the duplicate members ambiguously
            // (CS0111), so the callee may stay null; when it does bind, it is this file's X.
            var site = m.Body!.Values.Single();
            if (site.Callee is not null) Assert.Equal(t.Callables!["X()System.Int32"].Id, site.Callee);
            Assert.True(t.Types!.ContainsKey("N"));
        }
    }
}
