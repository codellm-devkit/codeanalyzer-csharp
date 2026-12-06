using System.Text.Json.Serialization;

namespace Cansharp.Schema;

// Repository artifact layer (spec docs/design/specs/v2-csharp-artifacts.md). Field names and
// meanings are the siblings' (Python PyArtifact / PyConfigKey / PyDependency, Go, Java, TS) — the
// parity clause; the only C#-only additions are dependency kind "project" and `target` (decision 8).

/// <summary>A non-source repository file (decision 1), keyed in application.artifacts by its path.</summary>
public sealed record Artifact
{
    // Decision 2: language-neutral can://<ns>/<app>/artifact/<repo-relative path>.
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("kind")] public string Kind => "artifact";
    [JsonPropertyName("path")] public required string Path { get; init; }

    // Decision 4: the syntax (xml|json|yaml|env|dockerfile|text); meaning lives in `roles`.
    [JsonPropertyName("format")] public required string Format { get; init; }

    [JsonPropertyName("roles")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public List<string>? Roles { get; init; }

    [JsonPropertyName("size_bytes")] public required long SizeBytes { get; init; }

    // Always the full file's hash, even when `source` is empty (org spec 2026-09-02).
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }

    // Decision 3: the whole file with --artifact-text, otherwise "" (never a prefix).
    [JsonPropertyName("source")] public string Source { get; init; } = "";

    // none|partial|full: how completely the artifact's structured content (dependencies, config
    // keys) was extracted — Python/TS meaning.
    [JsonPropertyName("extraction")] public string Extraction { get; init; } = "none";

    // Decisions 12–13: flattened, dotted config keys for config-eligible formats.
    [JsonPropertyName("config_keys")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public List<ConfigKey>? ConfigKeys { get; init; }
}

/// <summary>One flattened config key of a config artifact (Python PyConfigKey).</summary>
public sealed record ConfigKey
{
    [JsonPropertyName("id")] public required string Id { get; init; }          // <artifact-id>@key/<key>
    [JsonPropertyName("key")] public required string Key { get; init; }        // dotted; array index as a segment
    [JsonPropertyName("namespace")] public required string Namespace { get; init; }   // json|yaml|env

    // Only with --artifact-text (Python parity): the scalar value as written.
    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Value { get; init; }

    // Into the artifact's source text; best-effort.
    [JsonPropertyName("span")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Span? Span { get; init; }
}

/// <summary>A declared dependency (Python PyDependency), from a manifest artifact.</summary>
public sealed record Dependency
{
    [JsonPropertyName("name")] public required string Name { get; init; }

    // "nuget" for packages; absent for kind "project" (decision 8).
    [JsonPropertyName("ecosystem")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Ecosystem { get; init; }

    [JsonPropertyName("spec")] public string Spec { get; init; } = "";

    // runtime|build|dev (decision 10), or project (decision 8).
    [JsonPropertyName("kind")] public string Kind { get; init; } = "runtime";

    [JsonPropertyName("declared_in")] public required string DeclaredIn { get; init; }   // artifact id
    [JsonPropertyName("direct")] public bool Direct { get; init; } = true;

    [JsonPropertyName("locked_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LockedVersion { get; init; }

    // Decision 11: namespaces Roslyn bound from this package's assemblies (-a 2+).
    [JsonPropertyName("provides_imports")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public List<string>? ProvidesImports { get; init; }

    // declared + lockfile | installed-metadata (decisions 5, 9).
    [JsonPropertyName("prov")] public List<string> Prov { get; init; } = new() { "declared" };

    // Decision 8: for kind "project", the referenced .csproj's artifact id.
    [JsonPropertyName("target")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Target { get; init; }

    /// <summary>Decision 7: the version-less purl of a NuGet package (null for project refs).</summary>
    [JsonIgnore]
    public string? PackageId => Ecosystem == "nuget" ? $"pkg:nuget/{Name.ToLowerInvariant()}" : null;
}
