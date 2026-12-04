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

    private static string Q(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    private static string QList(IEnumerable<string> xs) =>
        "[" + string.Join(", ", xs.Select(Q)) + "]";
}
