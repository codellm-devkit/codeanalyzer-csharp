using System.Text;
using Cansharp.Core;
using Cansharp.Options;
using Cansharp.Schema;
using Xunit;

namespace Cansharp.Tests;

/// <summary>
/// #13: a call Roslyn cannot bind because the binding is deferred to run time by C# `dynamic`
/// (a dynamic receiver, or a dynamic argument with several overloads in play) is a run-time-value
/// call: is_dynamic, callee null, no edge (D-L2-indirect). A dynamic-argument call Roslyn still binds
/// to one method keeps its callee and edge; a genuine binding failure is NOT flagged.
/// </summary>
public sealed class DynamicInvocationTests : IDisposable
{
    private readonly string _dir;
    public DynamicInvocationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "cansharp-dyn-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "Dyn.cs"), """
            namespace Dyn;
            public class Target {
                public int Run(int x) => x;
                public static int S(dynamic v) => 0;
                public int Over(int x) => x;
                public int Over(string s) => 0;
            }
            public class Uses {
                dynamic _field = new Target();
                public dynamic Prop { get; set; } = new Target();
                public void All(Target t, dynamic d) {
                    d.Run(1);
                    _field.Run(2);
                    Prop.Run(3);
                    ((dynamic)t).Run(4);
                    d(5);
                    Target.S(d);
                    t.Run(d);
                    t.Over(d);
                    t.Run(6);
                    Missing.Nope(7);
                }
            }
            """);
    }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private (Dictionary<string, BodyNode> sites, AnalysisDocument doc, Callable all) Run()
    {
        var d = new Analyzer("0.2.0").Analyze(new AnalysisOptions { Input = _dir, AnalysisLevel = 2 });
        var m = d.Application.SymbolTable["Dyn.cs"];
        var src = Encoding.UTF8.GetBytes(m.Source);
        var all = m.Types["Dyn.Uses"].Callables!.Single(kv => kv.Key.StartsWith("All(")).Value;
        var sites = all.Body!.Values.ToDictionary(
            b => Encoding.UTF8.GetString(src[b.Span.Bytes[0]..b.Span.Bytes[1]]), b => b);
        return (sites, d, all);
    }

    [Theory]
    [InlineData("d.Run(1)")]
    [InlineData("_field.Run(2)")]
    [InlineData("Prop.Run(3)")]
    [InlineData("((dynamic)t).Run(4)")]
    [InlineData("d(5)")]
    [InlineData("t.Over(d)")]          // dynamic argument, two overloads: late-bound overload resolution
    public void Dynamically_bound_calls_are_is_dynamic_with_no_callee_and_no_edge(string text)
    {
        var (sites, doc, all) = Run();
        var b = sites[text];
        Assert.True(b.IsDynamic, $"{text} should be is_dynamic");
        Assert.Null(b.Callee);
        Assert.DoesNotContain(doc.Application.CallGraph ?? new(), e => e.Src == all.Id && e.Dst.Contains("Over("));
    }

    [Theory]
    [InlineData("Target.S(d)")]
    [InlineData("t.Run(d)")]
    [InlineData("t.Run(6)")]
    public void Calls_Roslyn_binds_to_one_method_stay_resolved(string text)
    {
        var (sites, _, _) = Run();
        Assert.False(sites[text].IsDynamic, $"{text} should not be is_dynamic");
        Assert.NotNull(sites[text].Callee);
    }

    [Fact]
    public void A_genuine_binding_failure_is_not_flagged_dynamic()
    {
        var (sites, _, _) = Run();
        Assert.False(sites["Missing.Nope(7)"].IsDynamic);
        Assert.Null(sites["Missing.Nope(7)"].Callee);
    }
}
