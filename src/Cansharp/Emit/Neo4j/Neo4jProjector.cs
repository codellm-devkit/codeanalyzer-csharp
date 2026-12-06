using System.Text;
using Cansharp.Schema;

namespace Cansharp.Emit.Neo4j;

/// <summary>
/// Co-primary Neo4j projection (seam present from day one). Per-language prefixed per D16:
/// nodes under :CsNode + a kind label; containment as CS_HAS_MODULE / CS_DECLARES /
/// CS_HAS_METHOD / CS_HAS_FIELD. Always full implemented depth. Emits Cypher.
///
/// L2 overlay (D-L2-neo4j): external callees → :CsNode:External nodes; a resolved call_graph edge
/// → CS_CALLS {weight, prov}. No CS_CALLS for a null/is_dynamic callee (the deferred-edge rule).
/// Endpoints join on the identical can:// ids used by analysis.json.
/// </summary>
public static class Neo4jProjector
{
    public static string ProjectCypher(AnalysisDocument a)
    {
        var sb = new StringBuilder();
        var app = a.Application;
        sb.AppendLine($"MERGE (app:CsNode:Application {{id: {Q(app.Id)}, name: {Q(app.Name)}}});");

        foreach (var (fileKey, module) in app.SymbolTable)
        {
            sb.AppendLine($"MERGE (m:CsNode:Module {{id: {Q(module.Id)}, file_key: {Q(fileKey)}}});");
            sb.AppendLine($"MATCH (app:Application {{id: {Q(app.Id)}}}), (m:Module {{id: {Q(module.Id)}}}) MERGE (app)-[:CS_HAS_MODULE]->(m);");

            foreach (var (_, type) in module.Types)
                ProjectType(sb, type, $"(p:Module {{id: {Q(module.Id)}}})");
        }

        ProjectArtifactLayer(sb, app);

        // L2 overlay. External callee nodes first (so CS_CALLS never dangles), then edges.
        foreach (var (_, ext) in app.ExternalSymbols ?? new())
            sb.AppendLine($"MERGE (e:CsNode:External {{id: {Q(ext.Id)}, name: {Q(ext.Name)}}});");

        foreach (var e in app.CallGraph ?? new())
        {
            sb.AppendLine(
                $"MATCH (s:CsNode {{id: {Q(e.Src)}}}), (d:CsNode {{id: {Q(e.Dst)}}}) " +
                $"MERGE (s)-[r:CS_CALLS]->(d) SET r.weight = {e.Weight}, r.prov = {QList(e.Prov)};");
        }
        return sb.ToString();
    }

    // §4.3/4.5: a type and, recursively, its nested types — each CS_DECLARES'd by its immediate
    // container (the module for a top-level type, the enclosing type for a nested one).
    private static void ProjectType(StringBuilder sb, TypeNode type, string parentMatch)
    {
        sb.AppendLine($"MERGE (t:CsNode:Type {{id: {Q(type.Id)}, kind: {Q(type.Kind)}}});");
        sb.AppendLine($"MATCH {parentMatch}, (t:Type {{id: {Q(type.Id)}}}) MERGE (p)-[:CS_DECLARES]->(t);");

        foreach (var (_, c) in type.Callables ?? new())
        {
            sb.AppendLine($"MERGE (c:CsNode:Callable {{id: {Q(c.Id)}, kind: {Q(c.Kind)}}});");
            sb.AppendLine($"MATCH (t:Type {{id: {Q(type.Id)}}}), (c:Callable {{id: {Q(c.Id)}}}) MERGE (t)-[:CS_HAS_METHOD]->(c);");
        }
        foreach (var (_, f) in type.Fields ?? new())
        {
            sb.AppendLine($"MERGE (f:CsNode:Field {{id: {Q(f.Id)}, kind: {Q(f.Kind)}}});");
            sb.AppendLine($"MATCH (t:Type {{id: {Q(type.Id)}}}), (f:Field {{id: {Q(f.Id)}}}) MERGE (t)-[:CS_HAS_FIELD]->(f);");
        }
        foreach (var (_, nested) in type.Types ?? new())
            ProjectType(sb, nested, $"(p:Type {{id: {Q(type.Id)}}})");
    }

    // Artifacts spec decision 19: the language-NEUTRAL layer shared with every analyzer (Python origin,
    // Go/Java/TS). :Artifact carries the :CsNode marker (its id sits under this app's can:// prefix);
    // :Package (purl-keyed) and :ConfigKey converge across analyzers, so they carry no marker. Nodes
    // MERGE on id alone and SET their properties, so a re-run updates rather than forks them.
    private static void ProjectArtifactLayer(StringBuilder sb, Application app)
    {
        foreach (var (_, a) in app.Artifacts ?? new())
        {
            sb.AppendLine($"MERGE (a:CsNode:Artifact {{id: {Q(a.Id)}}}) SET a.kind = 'artifact', a.path = {Q(a.Path)}, " +
                          $"a.format = {Q(a.Format)}, a.roles = {QList(a.Roles ?? new())}, a.size_bytes = {a.SizeBytes}, " +
                          $"a.sha256 = {Q(a.Sha256)}, a.source = {Q(a.Source)}, a.extraction = {Q(a.Extraction)};");
            sb.AppendLine($"MATCH (app:Application {{id: {Q(app.Id)}}}), (a:Artifact {{id: {Q(a.Id)}}}) MERGE (app)-[:HAS_ARTIFACT]->(a);");
            foreach (var k in a.ConfigKeys ?? new())
            {
                var props = $"k.key = {Q(k.Key)}, k.namespace = {Q(k.Namespace)}"
                            + (k.Value is null ? "" : $", k.value = {Q(k.Value)}")
                            + (k.Span is null ? "" : $", k.start_line = {k.Span.Start[0]}, k.end_line = {k.Span.End[0]}");
                sb.AppendLine($"MERGE (k:ConfigKey {{id: {Q(k.Id)}}}) SET {props};");
                sb.AppendLine($"MATCH (a:Artifact {{id: {Q(a.Id)}}}), (k:ConfigKey {{id: {Q(k.Id)}}}) MERGE (a)-[:DEFINES_CONFIG]->(k);");
            }
        }

        var packagesEmitted = new HashSet<string>(StringComparer.Ordinal);   // one node per package
        foreach (var d in app.Dependencies ?? new())
        {
            string rel = $"r.spec = {Q(d.Spec)}, r.direct = {(d.Direct ? "true" : "false")}, r.prov = {QList(d.Prov)}";
            if (d.Kind == "project")
            {
                if (d.Target is null) continue;   // referenced csproj outside the analyzed tree
                sb.AppendLine($"MATCH (a:Artifact {{id: {Q(d.DeclaredIn)}}}), (t:Artifact {{id: {Q(d.Target)}}}) " +
                              $"MERGE (a)-[r:DECLARES_DEPENDENCY {{_k: 'project'}}]->(t) SET {rel};");
                continue;
            }
            if (d.PackageId is not { } pid) continue;
            if (packagesEmitted.Add(pid))
                sb.AppendLine($"MERGE (p:Package {{id: {Q(pid)}}}) SET p.ecosystem = {Q(d.Ecosystem!)}, p.name = {Q(d.Name)};");
            sb.AppendLine($"MATCH (a:Artifact {{id: {Q(d.DeclaredIn)}}}), (p:Package {{id: {Q(pid)}}}) " +
                          $"MERGE (a)-[r:DECLARES_DEPENDENCY {{_k: {Q(d.Kind)}}}]->(p) SET {rel};");
            // LOCKS: only a real lockfile artifact pins a version (restore output under obj/ is no artifact).
            if (d.LockedVersion is { } v && d.Prov.Contains("lockfile"))
            {
                var dir = d.DeclaredIn[..(d.DeclaredIn.LastIndexOf('/') + 1)];
                var lockId = dir + "packages.lock.json";
                if (app.Artifacts?.Values.Any(x => x.Id == lockId) == true)
                    sb.AppendLine($"MATCH (l:Artifact {{id: {Q(lockId)}}}), (p:Package {{id: {Q(pid)}}}) MERGE (l)-[r:LOCKS]->(p) SET r.version = {Q(v)};");
            }
        }
    }

    // Escape so every statement stays on one line (artifact `source` is multi-line text); Cypher
    // understands \n / \r / \t escapes inside string literals.
    private static string Q(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'")
        .Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "'";

    private static string QList(IEnumerable<string> xs) =>
        "[" + string.Join(", ", xs.Select(Q)) + "]";
}
