using System.Text.Json;
using System.Text.RegularExpressions;
using Cansharp.Core;
using Cansharp.Emit;
using Cansharp.Options;
using Cansharp.Schema;
using Xunit;

namespace Cansharp.Tests;

/// <summary>
/// Group D unit 3 (#8): spec v2-csharp-type-identity-containment.md §4.10 (decisions 14–16) and
/// §4.6 (identity_version 3). Every type-valued field uses the signatureOf spelling; declaration
/// fields keep the nullable-reference `?`, receiver_type and ids never do. Gate 12 of spec §7.
/// </summary>
public sealed class TypeNameSpellingTests : IDisposable
{
    private readonly string _dir;
    public TypeNameSpellingTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "cansharp-unit3-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(_dir, name), content);
    private AnalysisDocument Analyze(int level) =>
        new Analyzer("0.2.0").Analyze(new AnalysisOptions { Input = _dir, AnalysisLevel = level });

    private const string Src = """
        #nullable enable
        using System;
        using System.Collections.Generic;
        namespace N;
        public interface IShape { }
        public class Base { }
        public class C : Base, IShape, IComparable<C>
        {
            public int Count;
            public string? Name { get; set; }
        public string? Title => Name;
            public int? Maybe;
            public List<int> Items { get; } = new();
            public string Greet(string who, int? times, ref long acc) => who.ToUpper();
            public int CompareTo(C? other) => Count.CompareTo(other?.Count ?? 0);
            public void Use(IEnumerable<int> xs) { Greet("a", 1, ref _l); xs.GetEnumerator(); }
            long _l;
        }
        public record P(int X, string? Label);
        """;

    [Fact]
    public void Gate12_declaration_fields_use_signatureOf_spelling_and_keep_nullability()
    {
        Write("C.cs", Src);
        var d = Analyze(2);
        var c = d.Application.SymbolTable["C.cs"].Types["N.C"];

        Assert.Equal(new[] { "N.Base" }, c.BaseTypes);
        Assert.Equal(new[] { "N.IShape", "System.IComparable<N.C>" }, c.Interfaces);
        Assert.Equal("System.Int32", c.Fields!["Count"].Type);
        Assert.Equal("System.String?", c.Fields!["Name"].Type);               // nullable reference keeps ?
        Assert.Equal("System.Nullable<System.Int32>", c.Fields!["Maybe"].Type); // value nullable expands
        Assert.Equal("System.Collections.Generic.List<System.Int32>", c.Fields!["Items"].Type);

        var greet = c.Callables!["Greet(System.String,System.Nullable<System.Int32>,ref System.Int64)System.String"];
        Assert.Equal(new[] { "System.String", "System.Nullable<System.Int32>", "System.Int64" },
                     greet.Parameters!.Select(p => p.Type));
        Assert.Equal("System.String", greet.ReturnType);
        var cmp = c.Callables!["CompareTo(N.C)System.Int32"];
        Assert.Equal("N.C?", cmp.Parameters!.Single().Type);
        Assert.Equal("System.String?", c.Callables!["Title#get"].ReturnType);   // auto-props have no #get (D-props)

        var p = d.Application.SymbolTable["C.cs"].Types["N.P"];
        Assert.Equal(new[] { "System.Int32", "System.String?" }, p.PositionalParameters!.Select(x => x.Type));
    }

    [Fact]
    public void Gate12_receiver_type_byte_equals_a_signatureOf_type_name()
    {
        Write("C.cs", Src);
        var d = Analyze(2);
        var c = d.Application.SymbolTable["C.cs"].Types["N.C"].Callables!;
        var receivers = c.Values.SelectMany(x => x.Body?.Values ?? Enumerable.Empty<BodyNode>())
            .Select(b => b.ReceiverType).Where(r => r is not null).ToList();
        Assert.Contains("System.String", receivers);                                     // who.ToUpper()
        Assert.Contains("System.Collections.Generic.IEnumerable<System.Int32>", receivers);  // xs.GetEnumerator()
        Assert.DoesNotContain(receivers, r => r!.Contains('?'));
        // external symbols' declaration fields follow the same spelling
        var toUpper = d.Application.ExternalSymbols!.Values.Single(e => e.Name == "ToUpper");
        Assert.Equal("System.String", toUpper.ReturnType);
    }

    [Fact]
    public void Gate12_no_type_valued_field_uses_a_keyword_alias()
    {
        Write("C.cs", Src);
        var json = JsonEmitter.Serialize(Analyze(2), indented: false);
        var fields = new[] { "type", "return_type", "receiver_type" };
        var alias = new Regex(@"^(?:.*[<,\s(])?(int|long|string|bool|double|float|decimal|object|char|byte|short|uint|ulong|ushort|sbyte|void)(?:[>,?\[\s)].*)?$");
        using var doc = JsonDocument.Parse(json);
        var bad = new List<string>();
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object)
                foreach (var prop in e.EnumerateObject())
                {
                    if (fields.Contains(prop.Name) && prop.Value.ValueKind == JsonValueKind.String
                        && alias.IsMatch(prop.Value.GetString()!)) bad.Add($"{prop.Name}={prop.Value}");
                    if (prop.Name is "base_types" or "interfaces")
                        foreach (var x in prop.Value.EnumerateArray()) if (alias.IsMatch(x.GetString()!)) bad.Add(x.GetString()!);
                    Walk(prop.Value);
                }
            else if (e.ValueKind == JsonValueKind.Array)
                foreach (var x in e.EnumerateArray()) Walk(x);
        }
        Walk(doc.RootElement);
        Assert.Empty(bad);
    }

    [Fact]
    public void Identity_version_is_3_on_envelope_and_application()
    {
        Write("C.cs", "namespace N; public class C { }");
        var d = Analyze(1);
        Assert.Equal(3, d.IdentityVersion);
        Assert.Equal(3, d.Application.IdentityVersion);
        Assert.Equal("2.0.0", d.SchemaVersion);
    }
}
