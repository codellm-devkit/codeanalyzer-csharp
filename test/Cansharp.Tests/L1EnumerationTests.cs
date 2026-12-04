using Cansharp.Core;
using Cansharp.Options;
using Cansharp.Schema;
using Xunit;

namespace Cansharp.Tests;

/// <summary>
/// Member-enumeration correctness in the L1 symbol table (SymbolTableBuilder) — the structural
/// foundation the L2 call graph is built on. Bugs found in code review (2026-11-18):
///   R7 nested types were dropped entirely (and their calls misclassified @external at L2);
///   R4 two partial declarations of one type IN ONE FILE clobbered each other;
///   R5 indexers were not enumerated (calls in their accessor bodies invisible);
///   R3 receiver_type was null for cast / conditional-access receivers.
/// </summary>
public sealed class L1EnumerationTests : IDisposable
{
    private readonly string _dir;
    public L1EnumerationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "cansharp-l1enum-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(_dir, name), content);
    private AnalysisDocument Analyze(int level) =>
        new Analyzer("0.2.0").Analyze(new AnalysisOptions { Input = _dir, AnalysisLevel = level });

    // Recursive: nested types live under their enclosing type's `types` (spec §4.3).
    private static IEnumerable<TypeNode> AllTypes(AnalysisDocument d) =>
        d.Application.SymbolTable.Values.SelectMany(m => Walk(m.Types));
    private static IEnumerable<TypeNode> Walk(Dictionary<string, TypeNode>? types) =>
        (types ?? new()).Values.SelectMany(t => new[] { t }.Concat(Walk(t.Types)));
    private static IEnumerable<Callable> AllCallables(AnalysisDocument d) =>
        AllTypes(d).SelectMany(t => t.Callables?.Values ?? Enumerable.Empty<Callable>());
    private static IEnumerable<BodyNode> AllCalls(AnalysisDocument d) =>
        AllCallables(d).SelectMany(c => c.Body?.Values ?? Enumerable.Empty<BodyNode>())
            .Where(b => b.Kind == "call");

    [Fact]
    public void R7_nested_type_is_captured_and_its_call_resolves_internally()
    {
        Write("C.cs", """
            public class Outer {
                public int OuterM() => new Inner().InnerM();
                public class Inner { public int InnerM() => 42; }
            }
            """);
        var d = Analyze(2);

        // Inner must exist as a type with its InnerM callable.
        var inner = AllTypes(d).SingleOrDefault(t => t.Id.EndsWith("Outer/Inner"));
        Assert.NotNull(inner);
        var innerM = inner!.Callables!.Values.Single(c => c.Signature.StartsWith("InnerM("));

        // OuterM's call to InnerM must resolve to the IN-PROJECT InnerM id, NOT an @external leaf.
        var edge = d.Application.CallGraph!.SingleOrDefault(e => e.Dst == innerM.Id);
        Assert.NotNull(edge); // internal edge present
        Assert.DoesNotContain(innerM.Id, "@external");
        // and nothing from this app leaked into external_symbols as a fake library callee
        var ext = d.Application.ExternalSymbols ?? new();
        Assert.DoesNotContain(ext.Keys, k => k.Contains("InnerM"));
    }

    [Fact]
    public void R4_single_file_partial_type_keeps_all_members()
    {
        Write("C.cs", """
            public partial class C { public int A() => B(); }
            public partial class C { public int B() => 1; }
            """);
        var d = Analyze(2);

        var ids = AllCallables(d).Select(c => c.Signature).ToList();
        Assert.Contains(ids, s => s.StartsWith("A("));   // first partial's member survives
        Assert.Contains(ids, s => s.StartsWith("B("));   // second partial's member survives

        // A()'s call to B() resolves to the in-project B.
        var b = AllCallables(d).Single(c => c.Signature.StartsWith("B("));
        Assert.Contains(d.Application.CallGraph!, e => e.Dst == b.Id);
    }

    [Fact]
    public void R5_indexer_accessor_body_calls_are_captured()
    {
        Write("C.cs", """
            public class C {
                int Helper() => 1;
                public int this[int i] { get { return Helper(); } }
            }
            """);
        var d = Analyze(2);

        var helper = AllCallables(d).Single(c => c.Signature.StartsWith("Helper("));
        // the call to Helper() inside the indexer getter must produce an edge
        Assert.Contains(d.Application.CallGraph!, e => e.Dst == helper.Id);
    }

    [Fact]
    public void R3_receiver_type_is_captured_for_conditional_cast_receiver()
    {
        Write("C.cs", """
            public class Other { public int M() => 1; }
            public class C {
                int Use(object o) => (o as Other)?.M() ?? 0;
            }
            """);
        var d = Analyze(2);

        var call = AllCalls(d).Single(b => (b.Callee ?? "").Contains("Other/M("));
        Assert.Equal("Other", ShortType(call.ReceiverType));
    }

    private static string? ShortType(string? t) => t?.Split('.').Last();
}
