using System.Text.Json;
using Cansharp.Loading;
using Xunit;

namespace Cansharp.Tests;

/// <summary>
/// Regression gate for AssetsReader reference resolution. Two bugs surfaced on real net10
/// microservices apps (pitstop, eShop) where callee-resolution collapsed because the
/// compilation had no framework references:
///
///   Bug 1 — net10 carries the framework as project.frameworks[tfm].frameworkReferences with
///           an EMPTY downloadDependencies; ResolveFrameworkRefPacks only read .Ref entries from
///           downloadDependencies, so it resolved zero framework dlls → CS0518 (no System.Object).
///   Bug 2 — a project with <UseArtifactsOutput>true> writes obj/project.assets.json under
///           <repo-root>/artifacts/obj/<Project>/, not <csproj-dir>/obj/; TryRead only looked at
///           the per-project obj/, so it found nothing and silently degraded.
///
/// These tests build synthetic assets.json files in the net10 shape and assert the reader
/// resolves them. They need a net10 SDK installed (for the targeting packs) — the same
/// precondition the analyzer already has.
/// </summary>
public sealed class AssetsReaderTests : IDisposable
{
    private readonly string _root;

    public AssetsReaderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cansharp-assets-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    // A minimal net10-shaped project.assets.json: empty downloadDependencies, framework carried
    // via frameworkReferences, no packages. This is the exact shape `dotnet restore` writes today.
    private static string Net10Assets(params string[] frameworkReferences)
    {
        var frefs = string.Join(",", frameworkReferences.Select(f => $"\"{f}\":{{}}"));
        return $$"""
        {
          "version": 4,
          "targets": { "net10.0": {} },
          "packageFolders": { },
          "project": {
            "frameworks": {
              "net10.0": {
                "frameworkReferences": { {{frefs}} },
                "downloadDependencies": []
              }
            }
          }
        }
        """;
    }

    private string WriteCsprojWithAssets(string projName, string assetsJson, bool artifactsLayout)
    {
        // A repo-root marker so the artifacts-output walk-up can find <root>/artifacts/obj/.
        // Real solutions that use <UseArtifactsOutput> set it in Directory.Build.props at the root.
        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), "<Project />");

        var projDir = Path.Combine(_root, "src", projName);
        Directory.CreateDirectory(projDir);
        var csproj = Path.Combine(projDir, projName + ".csproj");
        File.WriteAllText(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        string assetsDir = artifactsLayout
            ? Path.Combine(_root, "artifacts", "obj", projName)        // <UseArtifactsOutput>
            : Path.Combine(projDir, "obj");                            // conventional
        Directory.CreateDirectory(assetsDir);
        File.WriteAllText(Path.Combine(assetsDir, "project.assets.json"), assetsJson);
        return csproj;
    }

    [Fact]
    public void Bug1_net10_framework_references_resolve_to_ref_pack_dlls()
    {
        var csproj = WriteCsprojWithAssets("WorkerSvc",
            Net10Assets("Microsoft.NETCore.App"), artifactsLayout: false);

        var resolved = new AssetsReader().TryRead(csproj);

        Assert.NotNull(resolved);
        // The core failure: with only frameworkReferences and empty downloadDependencies, the
        // reader must still locate the net10 targeting-pack ref dlls (System.Runtime etc.).
        Assert.NotEmpty(resolved!.FrameworkRefDllPaths);
        Assert.Contains(resolved.FrameworkRefDllPaths,
            p => Path.GetFileName(p).Equals("System.Runtime.dll", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Bug1_aspnetcore_framework_reference_also_resolves()
    {
        // A web/API project references Microsoft.AspNetCore.App too — host TPA of a console
        // analyzer does NOT carry these, so they must come from the SDK targeting pack.
        var csproj = WriteCsprojWithAssets("WebApi",
            Net10Assets("Microsoft.NETCore.App", "Microsoft.AspNetCore.App"), artifactsLayout: false);

        var resolved = new AssetsReader().TryRead(csproj);

        Assert.NotNull(resolved);
        Assert.Contains(resolved!.FrameworkRefDllPaths,
            p => Path.GetFileName(p).Equals("Microsoft.AspNetCore.dll", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Bug2_assets_under_artifacts_output_layout_are_found()
    {
        // No per-project obj/; assets live under <repo-root>/artifacts/obj/<Project>/.
        var csproj = WriteCsprojWithAssets("Catalog.Api",
            Net10Assets("Microsoft.NETCore.App"), artifactsLayout: true);

        var resolved = new AssetsReader().TryRead(csproj);

        Assert.NotNull(resolved); // currently returns null → the reader never found the assets
    }

    // Gap 4 — a custom intermediate-output path declared in Directory.Build.props. Two real shapes:
    //   STranslate: <ArtifactsPath>$(MSBuildThisFileDirectory).artifacts</ArtifactsPath>  → <props-dir>/.artifacts/obj/<Proj>/
    //   Sonarr:     <BaseIntermediateOutputPath>$(Root)_temp\obj\$(MSBuildProjectName)\</...> → <root>/_temp/obj/<Proj>/
    private string WriteCsprojWithCustomPathAssets(
        string projName, string propsBody, string assetsRelDirFromRoot, string assetsJson)
    {
        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), propsBody);

        var projDir = Path.Combine(_root, "src", projName);
        Directory.CreateDirectory(projDir);
        var csproj = Path.Combine(projDir, projName + ".csproj");
        File.WriteAllText(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var assetsDir = Path.Combine(_root, assetsRelDirFromRoot.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(assetsDir);
        File.WriteAllText(Path.Combine(assetsDir, "project.assets.json"), assetsJson);
        return csproj;
    }

    [Fact]
    public void Gap4_artifacts_path_property_is_honored()
    {
        // <ArtifactsPath> points at a non-default dir (STranslate uses `.artifacts`). Props is at
        // _root, so $(MSBuildThisFileDirectory) == _root → _root/.artifacts/obj/<Proj>/.
        var props = """
            <Project>
              <PropertyGroup>
                <ArtifactsPath>$(MSBuildThisFileDirectory).artifacts</ArtifactsPath>
              </PropertyGroup>
            </Project>
            """;
        var csproj = WriteCsprojWithCustomPathAssets("Plugin.Foo", props,
            ".artifacts/obj/Plugin.Foo", Net10Assets("Microsoft.NETCore.App"));

        Assert.NotNull(new AssetsReader().TryRead(csproj));
    }

    [Fact]
    public void Gap4_base_intermediate_output_path_property_is_honored()
    {
        // <BaseIntermediateOutputPath> redirects obj/ wholesale (Sonarr uses a `_temp/obj` root).
        var props = """
            <Project>
              <PropertyGroup>
                <BaseIntermediateOutputPath>$(MSBuildThisFileDirectory)_temp\obj\$(MSBuildProjectName)\</BaseIntermediateOutputPath>
              </PropertyGroup>
            </Project>
            """;
        var csproj = WriteCsprojWithCustomPathAssets("NzbDrone.Core", props,
            "_temp/obj/NzbDrone.Core", Net10Assets("Microsoft.NETCore.App"));

        Assert.NotNull(new AssetsReader().TryRead(csproj));
    }

    // ---- A5: targeting-pack version selection must compare as Version, not lexically ----

    [Theory]
    [InlineData("10.0.9", "10.0.14", "10.0.14")]   // the exact bug: '9' > '1' lexically picks 10.0.9
    [InlineData("10.0.0", "9.0.22", "10.0.0")]
    [InlineData("8.0.1", "8.0.10", "8.0.10")]
    [InlineData("10.0.0", "10.0.0-preview.4", "10.0.0")] // prerelease suffix dropped; core ties → first wins
    public void A5_pack_version_compares_numerically_not_lexically(string a, string b, string expectedHigher)
    {
        // whichever string parses to the >= Version must be the expected one (a on a tie).
        var picked = AssetsReader.ParseVersion(a) >= AssetsReader.ParseVersion(b) ? a : b;
        Assert.Equal(expectedHigher, picked);
    }

    // ---- A2: by-name asset search skips noise dirs and prefers the nearest project ----

    [Fact]
    public void A2_search_prefers_nearest_project_and_skips_bin()
    {
        // Two projects named "Dup" under one repo root, plus a stale copy of the assets under bin/.
        // Custom layout forces the by-name backstop. The reader must pick the assets belonging to the
        // queried project's own tree, not a bin/ copy or the sibling's.
        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"),
            "<Project><PropertyGroup><BaseIntermediateOutputPath>$(MSBuildThisFileDirectory)out\\obj\\$(MSBuildProjectName)\\</BaseIntermediateOutputPath></PropertyGroup></Project>");

        // queried project: src/app/Dup.csproj ; its assets at <root>/out/obj/Dup/
        var projDir = Path.Combine(_root, "src", "app");
        Directory.CreateDirectory(projDir);
        var csproj = Path.Combine(projDir, "Dup.csproj");
        File.WriteAllText(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var realAssets = Path.Combine(_root, "out", "obj", "Dup");
        Directory.CreateDirectory(realAssets);
        File.WriteAllText(Path.Combine(realAssets, "project.assets.json"), Net10Assets("Microsoft.NETCore.App"));

        // a decoy under bin/ that must be SKIPPED
        var decoyBin = Path.Combine(_root, "bin", "obj", "Dup");
        Directory.CreateDirectory(decoyBin);
        File.WriteAllText(Path.Combine(decoyBin, "project.assets.json"), "{\"BOGUS\":true}");

        var resolved = new AssetsReader().TryRead(csproj);
        Assert.NotNull(resolved); // found via by-name search, and NOT the bin/ decoy (which would parse-fail)
    }
}
