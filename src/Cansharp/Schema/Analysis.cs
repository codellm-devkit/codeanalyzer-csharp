using System.Text.Json.Serialization;

namespace Cansharp.Schema;

/// <summary>The application root — carries the identity-scoped id and the symbol table.</summary>
public sealed record Application
{
    // Two-segment identity root (per python-sdk#440): can://<namespace>/<application>/csharp
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("kind")] public string Kind => "application";

    // application.name spine field (2026-09-23 spec). The resolved application name.
    [JsonPropertyName("name")] public required string Name { get; init; }

    // #440: raw resolved values retained so consumers don't re-parse the can:// id.
    [JsonPropertyName("application_name")] public required string ApplicationName { get; init; }
    [JsonPropertyName("identity_namespace")] public required string IdentityNamespace { get; init; }

    [JsonPropertyName("symbol_table")] public Dictionary<string, Module> SymbolTable { get; init; } = new();

    // call_graph appears at L2; param_in / param_out appear at L4 — all omitted when empty.
    [JsonPropertyName("call_graph")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public List<CallGraphEdge>? CallGraph { get; init; }

    // Artifacts spec (decisions 1–4, 12): recognized non-source files, keyed by repo-relative path.
    [JsonPropertyName("artifacts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Dictionary<string, Artifact>? Artifacts { get; init; }

    // Artifacts spec (decisions 5–11): declared NuGet packages and project references.
    [JsonPropertyName("dependencies")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public List<Dependency>? Dependencies { get; init; }

    // D-L2-external: library/BCL callees reached from this app, keyed by their @external id.
    [JsonPropertyName("external_symbols")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Dictionary<string, ExternalSymbol>? ExternalSymbols { get; init; }
}

/// <summary>
/// A call_graph edge (L2): callable → callable, at application scope. Immutable once written
/// (keystone) — never re-anchored to a statement. weight = number of call sites (D-L2-weight);
/// prov names the resolver (D-L2-prov: ["roslyn"]).
/// </summary>
public sealed record CallGraphEdge
{
    [JsonPropertyName("src")] public required string Src { get; init; }
    [JsonPropertyName("dst")] public required string Dst { get; init; }
    [JsonPropertyName("prov")] public required List<string> Prov { get; init; }
    [JsonPropertyName("weight")] public required int Weight { get; init; }
}

/// <summary>The analysis.json envelope. identity_version:2 is orthogonal to schema_version.</summary>
public sealed record AnalysisDocument
{
    [JsonPropertyName("schema_version")] public string SchemaVersion => "2.0.0";

    // #440 identity marker. Validated as an integer before model coercion by consumers.
    [JsonPropertyName("identity_version")] public int IdentityVersion => 2;

    [JsonPropertyName("language")] public string Language => "csharp";
    [JsonPropertyName("max_level")] public required int MaxLevel { get; init; }
    [JsonPropertyName("analyzer")] public required AnalyzerInfo Analyzer { get; init; }
    [JsonPropertyName("application")] public required Application Application { get; init; }
}

public sealed record AnalyzerInfo
{
    [JsonPropertyName("name")] public string Name => "codeanalyzer-csharp";
    [JsonPropertyName("version")] public required string Version { get; init; }
}
