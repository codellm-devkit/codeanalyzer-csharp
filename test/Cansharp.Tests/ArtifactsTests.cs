using System.Security.Cryptography;
using System.Text;
using Cansharp.Core;
using Cansharp.Options;
using Cansharp.Schema;
using Xunit;

namespace Cansharp.Tests;

/// <summary>
/// #16 (part 1 of #15): spec docs/design/specs/v2-csharp-artifacts.md decisions 1–13, gates 1–3.
/// A realistic little repo is written to a temp dir (obj/ can't be a committed fixture).
/// </summary>
public sealed class ArtifactsTests : IDisposable
{
    private readonly string _dir;
    public ArtifactsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "cansharp-art-" + Guid.NewGuid().ToString("N")[..8]);
        W("Directory.Packages.props", """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup><PackageVersion Include="Polly" Version="8.4.0" /></ItemGroup>
            </Project>
            """);
        W("global.json", """{ "sdk": { "version": "10.0.100" } }""");
        W("App.sln", "Microsoft Visual Studio Solution File, Format Version 12.00\n");
        W("Svc/Svc.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
                <PackageReference Include="Polly" />
                <PackageReference Include="StyleCop.Analyzers" Version="1.1.118" PrivateAssets="all" />
                <ProjectReference Include="../Lib/Lib.csproj" />
              </ItemGroup>
            </Project>
            """);
        W("Svc/packages.lock.json", """
            { "version": 1, "dependencies": { "net10.0": {
                "Newtonsoft.Json": { "type": "Direct", "requested": "[13.0.3, )", "resolved": "13.0.3" },
                "Polly": { "type": "Direct", "requested": "[8.4.0, )", "resolved": "8.4.0" } } } }
            """);
        W("Svc/Program.cs", "public class P { public static void Main() { } }");
        W("Svc/appsettings.json", """
            {
              // comments are allowed in appsettings
              "ConnectionStrings": { "Default": "Server=db" },
              "Db": { "Url": "postgres://x" },
              "Hosts": [ "a", { "Name": "b" } ],
              "Enabled": true
            }
            """);
        W("Svc/Properties/launchSettings.json", """{ "profiles": { "Svc": { "environmentVariables": { "ASPNETCORE_ENVIRONMENT": "Development" } } } }""");
        W("Svc/wwwroot/lib/jquery.min.js", "/* vendored */");
        W("Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><PackageReference Include="Serilog" Version="3.*" /></ItemGroup>
            </Project>
            """);
        W("Lib/obj/project.assets.json", """{ "version": 3, "libraries": { "Serilog/3.1.1": { "type": "package" } }, "targets": {}, "packageFolders": {}, "project": { "frameworks": {} } }""");
        W("Lib/Lib.cs", "public class L { }");
        W("Svc.Tests/Svc.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.11.0" />
                <PackageReference Include="xunit" Version="2.9.0" />
              </ItemGroup>
            </Project>
            """);
        W(".env", "# local\nexport Db__Url=postgres://env\nFEATURE_X=on\n");
        W("Dockerfile", "FROM mcr.microsoft.com/dotnet/aspnet:10.0\n");
        W("docker-compose.yml", "services:\n  web:\n    image: svc\n    ports:\n      - \"8080:80\"\n");
        W("Svc/bin/Debug/appsettings.json", "{}");
    }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private void W(string rel, string content)
    {
        var p = Path.Combine(_dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
    }
    private AnalysisDocument Analyze(int level = 1, bool text = false) =>
        new Analyzer("0.2.0").Analyze(new AnalysisOptions
        { Input = _dir, AnalysisLevel = level, Application = "app", Namespace = "ns", ArtifactText = text });

    [Fact]
    public void Gate1_recognized_formats_with_roles_and_neutral_ids()
    {
        var a = Analyze().Application.Artifacts!;
        var expected = new Dictionary<string, (string format, string[] roles)>
        {
            ["Directory.Packages.props"] = ("xml", new[] { "dependency-manifest" }),
            ["global.json"] = ("json", new[] { "tool-config" }),
            ["App.sln"] = ("text", new[] { "tool-config" }),
            ["Svc/Svc.csproj"] = ("xml", new[] { "dependency-manifest", "tool-config" }),
            ["Svc/packages.lock.json"] = ("json", new[] { "lockfile" }),
            ["Svc/appsettings.json"] = ("json", new[] { "tool-config" }),
            ["Svc/Properties/launchSettings.json"] = ("json", new[] { "tool-config" }),
            ["Lib/Lib.csproj"] = ("xml", new[] { "dependency-manifest", "tool-config" }),
            ["Svc.Tests/Svc.Tests.csproj"] = ("xml", new[] { "dependency-manifest", "tool-config" }),
            [".env"] = ("env", new[] { "env" }),
            ["Dockerfile"] = ("dockerfile", new[] { "container-image" }),
            ["docker-compose.yml"] = ("yaml", new[] { "service-topology" }),
        };
        Assert.Equal(expected.Keys.OrderBy(k => k, StringComparer.Ordinal), a.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var (path, (format, roles)) in expected)
        {
            Assert.Equal(format, a[path].Format);
            Assert.Equal(roles, a[path].Roles);
            Assert.Equal($"can://ns/app/artifact/{path}", a[path].Id);
        }
        // wwwroot assets, bin/obj and source files are not artifacts
        Assert.DoesNotContain(a.Keys, k => k.Contains("wwwroot") || k.Contains("/bin/") || k.Contains("/obj/") || k.EndsWith(".cs"));
    }

    [Fact]
    public void Gate2_source_only_with_artifact_text_hash_and_size_always()
    {
        var off = Analyze().Application.Artifacts!["Dockerfile"];
        var on = Analyze(text: true).Application.Artifacts!["Dockerfile"];
        var bytes = File.ReadAllBytes(Path.Combine(_dir, "Dockerfile"));
        Assert.Equal("", off.Source);
        Assert.Equal(Encoding.UTF8.GetString(bytes), on.Source);
        Assert.Equal(off.Sha256, on.Sha256);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), off.Sha256);
        Assert.Equal(bytes.Length, off.SizeBytes);
        Assert.Equal(on.SizeBytes, off.SizeBytes);
        Assert.Equal("none", off.Extraction);   // a Dockerfile has no structured extraction
    }

    [Fact]
    public void Gate1_dependencies_versions_kinds_and_project_refs()
    {
        var deps = Analyze().Application.Dependencies!;
        Dependency D(string name) => deps.Single(d => d.Name == name);
        string Art(string p) => $"can://ns/app/artifact/{p}";

        var nj = D("Newtonsoft.Json");
        Assert.Equal(("nuget", "13.0.3", "runtime", "13.0.3"), (nj.Ecosystem, nj.Spec, nj.Kind, nj.LockedVersion));
        Assert.Equal(new[] { "declared", "lockfile" }, nj.Prov);
        Assert.Equal(Art("Svc/Svc.csproj"), nj.DeclaredIn);
        Assert.Equal("pkg:nuget/newtonsoft.json", nj.PackageId);

        var polly = D("Polly");                        // central package management
        Assert.Equal(("8.4.0", "8.4.0"), (polly.Spec, polly.LockedVersion));

        Assert.Equal("build", D("StyleCop.Analyzers").Kind);       // PrivateAssets="all"

        var serilog = D("Serilog");                    // no lock file: restore output
        Assert.Equal(("3.*", "3.1.1"), (serilog.Spec, serilog.LockedVersion));
        Assert.Equal(new[] { "declared", "installed-metadata" }, serilog.Prov);

        Assert.Equal("dev", D("xunit").Kind);         // declared in a test project
        Assert.Equal("dev", D("Microsoft.NET.Test.Sdk").Kind);

        var lib = deps.Single(d => d.Kind == "project");
        Assert.Equal(("Lib", "../Lib/Lib.csproj", Art("Lib/Lib.csproj"), Art("Svc/Svc.csproj")),
                     (lib.Name, lib.Spec, lib.Target, lib.DeclaredIn));
        Assert.Null(lib.Ecosystem);
        Assert.Null(lib.PackageId);

        Assert.All(deps, d => Assert.True(d.Direct));                 // decision 6: direct only
        Assert.Equal(7, deps.Count);   // 6 PackageReferences + 1 ProjectReference
        var art = Analyze().Application.Artifacts!;
        Assert.Equal("full", art["Svc/Svc.csproj"].Extraction);
        Assert.Equal("full", art["Svc/packages.lock.json"].Extraction);
    }

    [Fact]
    public void Gate3_config_keys_are_dotted_flattened_and_spanned()
    {
        var art = Analyze(text: true).Application.Artifacts!;
        var app = art["Svc/appsettings.json"];
        Assert.Equal("full", app.Extraction);
        var keys = app.ConfigKeys!.ToDictionary(k => k.Key);
        Assert.Equal(new[] { "ConnectionStrings.Default", "Db.Url", "Enabled", "Hosts.0", "Hosts.1.Name" },
                     keys.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.All(keys.Values, k => Assert.Equal("json", k.Namespace));
        Assert.Equal("Server=db", keys["ConnectionStrings.Default"].Value);
        Assert.Equal("true", keys["Enabled"].Value);
        Assert.Equal($"{app.Id}@key/Db.Url", keys["Db.Url"].Id);
        // span slices the artifact source at the key's property
        var src = Encoding.UTF8.GetBytes(app.Source);
        var s = keys["Db.Url"].Span!;
        Assert.StartsWith("\"Url\"", Encoding.UTF8.GetString(src[s.Bytes[0]..s.Bytes[1]]));

        var env = art[".env"].ConfigKeys!.ToDictionary(k => k.Key);
        Assert.Equal(new[] { "Db__Url", "FEATURE_X" }, env.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.All(env.Values, k => Assert.Equal("env", k.Namespace));

        var compose = art["docker-compose.yml"].ConfigKeys!.Select(k => k.Key);
        Assert.Contains("services.web.image", compose);
        Assert.Contains("services.web.ports.0", compose);

        // values only with --artifact-text
        Assert.All(Analyze().Application.Artifacts!["Svc/appsettings.json"].ConfigKeys!, k => Assert.Null(k.Value));
    }

    [Fact]
    public void Artifacts_are_identical_at_L1_and_L2()
    {
        var l1 = System.Text.Json.JsonSerializer.Serialize(Analyze(1).Application.Artifacts!);
        var l2 = System.Text.Json.JsonSerializer.Serialize(Analyze(2).Application.Artifacts!);
        Assert.Equal(l1, l2);
    }

    [Fact]
    public void Decision11_provides_imports_maps_package_assemblies_to_bound_namespaces()
    {
        W("Pkg/Pkg.csproj", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Polly" Version="8.4.0" /></ItemGroup></Project>""");
        W("Pkg/obj/project.assets.json", """
            { "version": 3, "libraries": { "Polly/8.4.0": { "type": "package" } },
              "targets": { "net10.0": { "Polly/8.4.0": { "compile": { "lib/net8.0/Polly.Core.dll": {}, "lib/net8.0/Polly.dll": {} } } } },
              "packageFolders": {}, "project": { "frameworks": {} } }
            """);
        var deps = new List<Dependency> { new() { Name = "Polly", Ecosystem = "nuget", DeclaredIn = "can://ns/app/artifact/Pkg/Pkg.csproj" } };
        var bound = new HashSet<(string, string)> { ("Polly.Core", "Polly.Retry"), ("Polly", "Polly"), ("Other", "Elsewhere") };
        var filled = Cansharp.Artifacts.ProvidesImports.Fill(deps, _dir, "can://ns/app/artifact/", bound);
        Assert.Equal(new[] { "Polly", "Polly.Retry" }, filled.Single().ProvidesImports);
    }

    [Fact]
    public void Decision19_neutral_graph_layer_is_projected()
    {
        var d = Analyze(1, text: true);
        var cy = Cansharp.Emit.Neo4j.Neo4jProjector.ProjectCypher(d);
        string app = d.Application.Id, csproj = "can://ns/app/artifact/Svc/Svc.csproj";
        Assert.Contains($"MERGE (a:CsNode:Artifact {{id: '{csproj}'}})", cy);
        Assert.Contains("SET a.kind = 'artifact', a.path = 'Svc/Svc.csproj', a.format = 'xml'", cy);
        Assert.Contains($"MATCH (app:Application {{id: '{app}'}}), (a:Artifact {{id: '{csproj}'}}) MERGE (app)-[:HAS_ARTIFACT]->(a);", cy);
        Assert.Contains("MERGE (p:Package {id: 'pkg:nuget/newtonsoft.json'}) SET p.ecosystem = 'nuget', p.name = 'Newtonsoft.Json';", cy);
        Assert.Contains($"(a:Artifact {{id: '{csproj}'}}), (p:Package {{id: 'pkg:nuget/newtonsoft.json'}}) MERGE (a)-[r:DECLARES_DEPENDENCY {{_k: 'runtime'}}]->(p) SET r.spec = '13.0.3', r.direct = true, r.prov = ['declared', 'lockfile'];", cy);
        Assert.Contains("(l:Artifact {id: 'can://ns/app/artifact/Svc/packages.lock.json'}), (p:Package {id: 'pkg:nuget/newtonsoft.json'}) MERGE (l)-[r:LOCKS]->(p) SET r.version = '13.0.3';", cy);
        Assert.Contains($"(a:Artifact {{id: '{csproj}'}}), (t:Artifact {{id: 'can://ns/app/artifact/Lib/Lib.csproj'}}) MERGE (a)-[r:DECLARES_DEPENDENCY {{_k: 'project'}}]->(t)", cy);
        var key = "can://ns/app/artifact/Svc/appsettings.json@key/Db.Url";
        Assert.Contains($"MERGE (k:ConfigKey {{id: '{key}'}}) SET k.key = 'Db.Url', k.namespace = 'json', k.value = 'postgres://x'", cy);
        Assert.Contains($"(k:ConfigKey {{id: '{key}'}}) MERGE (a)-[:DEFINES_CONFIG]->(k);", cy);
    }

    [Theory]
    [InlineData("<Project Sdk=\"MSTest.Sdk/3.6.4\"><ItemGroup><PackageReference Include=\"NSubstitute\" Version=\"5.1.0\" /></ItemGroup></Project>", "")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"NSubstitute\" Version=\"5.1.0\" /><PackageReference Include=\"NUnit\" Version=\"4.2.0\" /></ItemGroup></Project>", "")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"NSubstitute\" Version=\"5.1.0\" /></ItemGroup></Project>",
                "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>")]
    public void Test_projects_are_recognized_by_sdk_framework_or_inherited_property(string csproj, string buildProps)
    {
        W("tests/T/T.csproj", csproj);
        if (buildProps.Length > 0) W("tests/Directory.Build.props", buildProps);
        var deps = Analyze().Application.Dependencies!;
        Assert.Equal("dev", deps.Single(d => d.Name == "NSubstitute").Kind);
    }

    [Fact]
    public void Multi_document_yaml_keys_are_prefixed_by_document_index_and_ids_are_unique()
    {
        W("k8s/app.yaml", "apiVersion: v1\nkind: Service\nmetadata:\n  name: web\n---\napiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: web\n");
        W("Svc/appsettings.Dup.json", """{ "A": 1, "A": 2, "B": 3 }""");
        var art = Analyze().Application.Artifacts!;
        var k8s = art["k8s/app.yaml"].ConfigKeys!.Select(k => k.Key).ToList();
        Assert.Equal(new[] { "0.apiVersion", "0.kind", "0.metadata.name", "1.apiVersion", "1.kind", "1.metadata.name" }, k8s);
        Assert.Equal("full", art["k8s/app.yaml"].Extraction);
        // single-document files keep plain keys
        Assert.Contains("services.web.image", art["docker-compose.yml"].ConfigKeys!.Select(k => k.Key));
        // a duplicate property keeps the first key; the artifact is partial; ids stay unique
        var dup = art["Svc/appsettings.Dup.json"];
        Assert.Equal(new[] { "A", "B" }, dup.ConfigKeys!.Select(k => k.Key));
        Assert.Equal("partial", dup.Extraction);
        var all = art.Values.SelectMany(a => a.ConfigKeys ?? new()).Select(k => k.Id).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
    }
}
