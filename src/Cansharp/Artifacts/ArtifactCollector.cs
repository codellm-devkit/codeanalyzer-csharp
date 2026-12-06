using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Cansharp.Ids;
using Cansharp.Schema;

namespace Cansharp.Artifacts;

/// <summary>
/// Repository artifact layer (spec docs/design/specs/v2-csharp-artifacts.md, decisions 1–13).
/// Parse-only: discovers recognized non-source files, hashes them, extracts dotted config keys and
/// NuGet / project dependencies. Identical at every analysis level (decision 18) except
/// provides_imports, which the L2 pass fills afterwards.
/// </summary>
public sealed class ArtifactCollector(CanId canId, bool captureText)
{
    public sealed record Result(Dictionary<string, Artifact> Artifacts, List<Dependency> Dependencies);

    // Never artifacts: build output, VCS/IDE state, vendored web assets (decision 1).
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    { "bin", "obj", ".git", ".vs", ".idea", "node_modules", "wwwroot", "packages", "TestResults" };

    // (matcher, format, roles); first match wins. Roles are the siblings' vocabulary.
    private static readonly (Func<string, string, bool> Match, string Format, string[] Roles)[] Rules =
    {
        ((_, n) => n.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase), "xml", new[] { "dependency-manifest", "tool-config" }),
        ((_, n) => n.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase), "xml", new[] { "dependency-manifest" }),
        ((_, n) => n.EndsWith(".props", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".targets", StringComparison.OrdinalIgnoreCase), "xml", new[] { "tool-config" }),
        ((_, n) => n.Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase), "json", new[] { "lockfile" }),
        ((_, n) => n.EndsWith(".sln", StringComparison.OrdinalIgnoreCase), "text", new[] { "tool-config" }),
        ((_, n) => n.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase), "xml", new[] { "tool-config" }),
        ((_, n) => n.Equals("global.json", StringComparison.OrdinalIgnoreCase), "json", new[] { "tool-config" }),
        ((_, n) => n.Equals("nuget.config", StringComparison.OrdinalIgnoreCase), "xml", new[] { "tool-config" }),
        ((_, n) => n.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase), "json", new[] { "tool-config" }),
        ((_, n) => n.Equals("launchSettings.json", StringComparison.OrdinalIgnoreCase), "json", new[] { "tool-config" }),
        ((_, n) => n == ".env" || n.StartsWith(".env.", StringComparison.Ordinal), "env", new[] { "env" }),
        ((_, n) => n.StartsWith("Dockerfile", StringComparison.Ordinal) || n.EndsWith(".dockerfile", StringComparison.OrdinalIgnoreCase), "dockerfile", new[] { "container-image" }),
        ((_, n) => (n.StartsWith("docker-compose", StringComparison.OrdinalIgnoreCase) || n.StartsWith("compose.", StringComparison.OrdinalIgnoreCase)) && IsYaml(n), "yaml", new[] { "service-topology" }),
        ((p, n) => p.StartsWith(".github/workflows/", StringComparison.Ordinal) && IsYaml(n), "yaml", new[] { "ci" }),
        ((_, n) => IsYaml(n), "yaml", new[] { "tool-config" }),
    };

    private static bool IsYaml(string n) =>
        n.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase);

    public Result Collect(string inputRoot)
    {
        var root = Path.GetFullPath(inputRoot);
        var artifacts = new Dictionary<string, Artifact>(StringComparer.Ordinal);
        foreach (var abs in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(root, abs).Replace('\\', '/');
            if (rel.Split('/')[..^1].Any(SkipDirs.Contains)) continue;
            var name = Path.GetFileName(rel);
            var rule = Rules.FirstOrDefault(r => r.Match(rel, name));
            if (rule.Match is null) continue;
            artifacts[rel] = Read(abs, rel, rule.Format, rule.Roles);
        }

        var deps = new DependencyExtractor(root, ArtifactId, artifacts).Extract();
        // Manifests and lockfiles: extraction reflects dependency parsing (Python parity).
        foreach (var (path, ext) in deps.Extraction)
            artifacts[path] = artifacts[path] with { Extraction = ext };
        return new Result(artifacts, deps.Dependencies);
    }

    private string ArtifactId(string rel) => $"{canId.ApplicationRoot}/artifact/{rel}";

    private Artifact Read(string abs, string rel, string format, string[] roles)
    {
        var bytes = File.ReadAllBytes(abs);
        string? text = TryDecode(bytes);
        string id = ArtifactId(rel);

        List<ConfigKey>? keys = null;
        string extraction = "none";
        if (text is not null && ConfigKeyExtractor.Eligible(rel, format))
        {
            (keys, bool complete) = ConfigKeyExtractor.Extract(id, format, text, captureText);
            extraction = complete ? "full" : "partial";
        }

        return new Artifact
        {
            Id = id,
            Path = rel,
            Format = format,
            Roles = roles.ToList(),
            SizeBytes = bytes.LongLength,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Source = captureText ? text ?? "" : "",
            Extraction = extraction,
            ConfigKeys = keys is { Count: > 0 } ? keys : null,
        };
    }

    private static string? TryDecode(byte[] bytes)
    {
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('﻿'); }
        catch (DecoderFallbackException) { return null; }
    }
}
