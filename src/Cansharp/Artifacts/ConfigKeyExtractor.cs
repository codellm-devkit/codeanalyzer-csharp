using System.Buffers;
using System.Text;
using System.Text.Json;
using Cansharp.Schema;

namespace Cansharp.Artifacts;

/// <summary>
/// Flattened, dotted config keys (decisions 12–13, Python PyConfigKey parity): nested objects join
/// with ".", array elements use their index as a segment (`Hosts.1.Name`). Leaves only. `value` only
/// when artifact text is captured. Spans index the artifact's source (UTF-8 bytes, 1-based line:col).
/// </summary>
public static class ConfigKeyExtractor
{
    /// <summary>Config-eligible artifacts: appsettings / launchSettings JSON, .env, and YAML.</summary>
    public static bool Eligible(string rel, string format)
    {
        var name = Path.GetFileName(rel);
        return format switch
        {
            "json" => name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
                      || name.Equals("launchSettings.json", StringComparison.OrdinalIgnoreCase),
            "env" or "yaml" => true,
            _ => false,
        };
    }

    /// <returns>The keys, and whether the whole file was understood (false ⇒ extraction "partial").</returns>
    public static (List<ConfigKey> Keys, bool Complete) Extract(string artifactId, string format, string text, bool withValues)
    {
        var lines = new LineIndex(text);
        var keys = new List<ConfigKey>();
        bool complete = format switch
        {
            "json" => Json(text, lines, Add),
            "env" => Env(text, lines, Add),
            "yaml" => Yaml(text, lines, Add),
            _ => true,
        };
        // Ids must be unique: a repeated key (JSON allows duplicate properties) keeps its first
        // occurrence, and the artifact is marked partial rather than emitting one id twice.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = keys.Where(k => seen.Add(k.Key)).ToList();
        if (unique.Count != keys.Count) complete = false;
        return (unique, complete);

        void Add(string key, string ns, string? value, int startByte, int endByte) => keys.Add(new ConfigKey
        {
            Id = $"{artifactId}@key/{key}",
            Key = key,
            Namespace = ns,
            Value = withValues ? value : null,
            Span = lines.Span(startByte, endByte),
        });
    }

    private delegate void Sink(string key, string ns, string? value, int startByte, int endByte);

    // ---- JSON (appsettings allows comments and trailing commas) ----
    // Frame stack: each open container records its own path segment and, for arrays, the next index.
    private static bool Json(string text, LineIndex lines, Sink add)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
        { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var frames = new List<(string? Segment, bool IsArray, int Next)>();
        string? pendingName = null;
        int pendingStart = -1;
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    pendingName = reader.GetString();
                    pendingStart = (int)reader.TokenStartIndex;
                    continue;
                }
                if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
                {
                    frames.RemoveAt(frames.Count - 1);
                    continue;
                }
                // A value: its segment is the pending property name, or the parent array's next index.
                string? segment = null;
                int start = (int)reader.TokenStartIndex;
                if (frames.Count > 0 && frames[^1].IsArray)
                {
                    var f = frames[^1];
                    segment = f.Next.ToString();
                    frames[^1] = f with { Next = f.Next + 1 };
                }
                else if (pendingName is not null) { segment = pendingName; start = pendingStart; }
                pendingName = null;

                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    frames.Add((segment, reader.TokenType == JsonTokenType.StartArray, 0));
                    continue;
                }
                var path = frames.Select(f => f.Segment).Append(segment).Where(x => x is not null);
                int end = (int)reader.BytesConsumed;
                add(string.Join('.', path), "json", Scalar(ref reader), start, end);
            }
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static string? Scalar(ref Utf8JsonReader r) => r.TokenType switch
    {
        JsonTokenType.String => r.GetString(),
        JsonTokenType.True => "true",
        JsonTokenType.False => "false",
        JsonTokenType.Null => null,
        _ => Encoding.UTF8.GetString(r.HasValueSequence ? r.ValueSequence.ToArray() : r.ValueSpan.ToArray()),
    };

    // ---- .env: KEY=VALUE lines; `export ` prefix and # comments allowed ----
    private static bool Env(string text, LineIndex lines, Sink add)
    {
        bool complete = true;
        foreach (var (line, startByte) in lines.Lines())
        {
            var t = line.TrimStart();
            if (t.Length == 0 || t.StartsWith('#')) continue;
            int lead = Encoding.UTF8.GetByteCount(line[..(line.Length - t.Length)]);
            if (t.StartsWith("export ", StringComparison.Ordinal)) { lead += 7; t = t[7..].TrimStart(); }
            int eq = t.IndexOf('=');
            if (eq <= 0) { complete = false; continue; }
            var key = t[..eq].Trim();
            var value = t[(eq + 1)..].Trim().Trim('"', '\'');
            int s = startByte + lead;
            add(key, "env", value, s, s + Encoding.UTF8.GetByteCount(t.TrimEnd()));
        }
        return complete;
    }

    // ---- YAML, best-effort block subset: mappings, `- ` sequences, scalars, comments. Flow
    // collections, anchors/aliases, tags and block scalars are skipped and mark it partial. ----
    // Frame stack: (indent, path segment, next sequence index). A `key:` with no value opens a frame;
    // a `- ` item takes the next index of the nearest frame at or above its indent.
    private static bool Yaml(string text, LineIndex lines, Sink add)
    {
        bool complete = true;
        var frames = new List<(int Indent, string Segment, int Next)>();
        // Multi-document files (k8s manifests): each key gets its document index as a leading segment,
        // so `apiVersion` in two documents stays two ids (user decision, #16).
        bool multi = DocumentCount(lines) > 1;
        int doc = 0;
        bool docHasContent = false;
        foreach (var (raw, startByte) in lines.Lines())
        {
            var line = StripComment(raw);
            var t = line.Trim();
            if (IsDocumentMarker(raw))
            {
                if (docHasContent) { doc++; docHasContent = false; }
                frames.Clear();
                continue;
            }
            if (t.Length == 0) continue;
            docHasContent = true;
            if (multi && frames.Count == 0) frames.Add((-1, doc.ToString(), 0));
            int indent = line.Length - line.TrimStart().Length;
            int at = startByte + Encoding.UTF8.GetByteCount(raw[..indent]);

            if (t == "-" || t.StartsWith("- "))
            {
                while (frames.Count > 0 && frames[^1].Indent > indent) frames.RemoveAt(frames.Count - 1);
                if (frames.Count == 0) { complete = false; continue; }
                var parent = frames[^1];
                frames[^1] = parent with { Next = parent.Next + 1 };
                string idx = parent.Next.ToString();
                var item = t.Length > 1 ? t[2..].Trim() : "";
                if (item.Length == 0) { complete = false; continue; }
                if (KeyColon(item) < 0)
                {
                    if (!Plain(item)) { complete = false; continue; }
                    add(Join(frames.Select(f => f.Segment).Append(idx)), "yaml", Unquote(item), at + 2, at + Encoding.UTF8.GetByteCount(t));
                    continue;
                }
                // `- key: value` opens a mapping element; its keys sit at indent + 2.
                frames.Add((indent + 1, idx, 0));
                Pair(item, indent + 2, at + 2);
                continue;
            }
            Pair(t, indent, at);
        }
        return complete;

        void Pair(string t, int indent, int at)
        {
            while (frames.Count > 0 && frames[^1].Indent >= indent) frames.RemoveAt(frames.Count - 1);
            int colon = KeyColon(t);
            if (colon < 0) { complete = false; return; }
            var key = Unquote(t[..colon].Trim());
            var rest = t[(colon + 1)..].Trim();
            if (rest.Length == 0) { frames.Add((indent, key, 0)); return; }
            if (!Plain(rest)) { complete = false; return; }
            add(Join(frames.Select(f => f.Segment).Append(key)), "yaml", Unquote(rest), at, at + Encoding.UTF8.GetByteCount(t));
        }
        static string Join(IEnumerable<string> segments) => string.Join('.', segments);
    }

    private static bool IsDocumentMarker(string raw) =>
        raw.StartsWith("---", StringComparison.Ordinal) || raw.StartsWith("...", StringComparison.Ordinal);

    /// <summary>Documents that hold content (a leading or trailing `---` doesn't count as one).</summary>
    private static int DocumentCount(LineIndex lines)
    {
        int count = 0; bool content = false;
        foreach (var (raw, _) in lines.Lines())
        {
            if (IsDocumentMarker(raw)) { if (content) count++; content = false; continue; }
            if (StripComment(raw).Trim().Length > 0) content = true;
        }
        return count + (content ? 1 : 0);
    }

    private static int KeyColon(string t)
    {
        bool sq = false, dq = false;
        for (int i = 0; i < t.Length; i++)
        {
            char c = t[i];
            if (c == '\'' && !dq) sq = !sq;
            else if (c == '"' && !sq) dq = !dq;
            else if (c == ':' && !sq && !dq && (i + 1 == t.Length || t[i + 1] == ' ')) return i;
        }
        return -1;
    }

    // A value we can take as a scalar: not a flow collection, anchor/alias, tag or block scalar.
    private static bool Plain(string v) => !(v.StartsWith('{') || v.StartsWith('[') || v.StartsWith('&')
        || v.StartsWith('*') || v.StartsWith('!') || v.StartsWith('|') || v.StartsWith('>'));

    private static string Unquote(string v) =>
        v.Length >= 2 && ((v[0] == '"' && v[^1] == '"') || (v[0] == '\'' && v[^1] == '\'')) ? v[1..^1] : v;

    private static string StripComment(string line)
    {
        bool sq = false, dq = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\'' && !dq) sq = !sq;
            else if (c == '"' && !sq) dq = !dq;
            else if (c == '#' && !sq && !dq && (i == 0 || char.IsWhiteSpace(line[i - 1]))) return line[..i];
        }
        return line;
    }

    /// <summary>UTF-8 byte offset → 1-based line / UTF-16 column, for artifact text.</summary>
    private sealed class LineIndex
    {
        private readonly string _text;
        private readonly List<(int ByteStart, int CharStart)> _lineStarts = new() { (0, 0) };
        public LineIndex(string text)
        {
            _text = text;
            int b = 0;
            for (int i = 0; i < text.Length; i++)
            {
                b += Encoding.UTF8.GetByteCount(text.AsSpan(i, char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1));
                if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length) i++;
                if (text[i] == '\n') _lineStarts.Add((b, i + 1));
            }
        }
        public IEnumerable<(string Line, int ByteStart)> Lines()
        {
            for (int n = 0; n < _lineStarts.Count; n++)
            {
                int cs = _lineStarts[n].CharStart;
                int ce = n + 1 < _lineStarts.Count ? _lineStarts[n + 1].CharStart : _text.Length;
                yield return (_text[cs..ce].TrimEnd('\n', '\r'), _lineStarts[n].ByteStart);
            }
        }
        public Span Span(int startByte, int endByte) => new()
        {
            Start = Pos(startByte),
            End = Pos(endByte),
            Bytes = new[] { startByte, endByte },
        };
        private int[] Pos(int b)
        {
            int n = _lineStarts.FindLastIndex(l => l.ByteStart <= b);
            var (lb, lc) = _lineStarts[n];
            var prefix = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(_text[lc..])[..Math.Min(b - lb, Encoding.UTF8.GetByteCount(_text[lc..]))]);
            return new[] { n + 1, prefix.Length + 1 };
        }
    }
}
