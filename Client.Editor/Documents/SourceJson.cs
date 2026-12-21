using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Client.Editor.Documents;

/// <summary>
/// Writes hand-authored JSON files (levels, prefabs, the project manifest) back the way their author laid them out.
/// What didn't change is copied from the old text as it is; what did keeps its comments, blank lines, member order and
/// whether it was on one line.
/// </summary>
/// <remarks>
/// A comment belongs to the member or element below it, or before it on its line, and goes with that when it is deleted.
/// Elements of a list are recognized by content first, then by <c>name</c>, then by place.
/// </remarks>
public static class SourceJson
{
    private const string Indent = "  ";

    private static readonly JsonSerializerOptions Unescaped = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>New objects and lists stay on one line up to this column.</summary>
    private const i32 MaxInlineWidth = 120;

    /// <param name="source">The text to keep the layout of; null for a new file.</param>
    /// <exception cref="JsonException"><paramref name="source"/> isn't JSON.</exception>
    public static string Write(JsonNode value, string? source)
    {
        var next = SourceSyntax.Parse(value.ToJsonString(Unescaped));
        var old = source is null ? null : SourceSyntax.Parse(source);
        if (old is not null && next.SameValue(old)) return source!;
        var writer = new Writer(source?.Contains("\r\n") == true ? "\r\n" : "\n");
        writer.Document(next, old);
        return writer.ToString();
    }

    private sealed class Writer(string newLine)
    {
        private readonly StringBuilder _text = new();

        public override string ToString() => _text.ToString();

        public void Document(SourceSyntax next, SourceSyntax? old)
        {
            foreach (var line in old?.Before ?? []) Line(line, "");
            Value(next, old, "", inline: false);
            foreach (var line in old?.After ?? []) _text.Append(newLine).Append(line);
            _text.Append(newLine);
        }

        private void Value(SourceSyntax next, SourceSyntax? old, string indent, bool inline)
        {
            if (old is not null && next.SameValue(old) && !(inline && old.IsMultiline))
            {
                Copy(old, indent);
                return;
            }

            if (next.Kind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                _text.Append(next.Text);
                return;
            }

            if (old?.Kind != next.Kind) old = null;
            var (open, close) = next.Kind == JsonValueKind.Object ? ('{', '}') : ('[', ']');
            if (next.Items.Count == 0 && old is not { Tail.Count: > 0 })
            {
                _text.Append(open).Append(close);
                return;
            }

            var items = next.Kind == JsonValueKind.Object ? MatchMembers(next, old) : MatchElements(next, old);
            var onOneLine = old is { Items.Count: > 0 }
                ? !old.IsMultiline && next.HoldsObjectLists == old.HoldsObjectLists
                : !next.HoldsObjectLists && FitsOnLine(next);
            if (inline || onOneLine)
                Inline(items, open, close);
            else
                Lines(items, old, indent, open, close);
        }

        private void Inline(List<(SourceItem Next, SourceItem? Old)> items, char open, char close)
        {
            var space = open == '{' ? " " : "";
            _text.Append(open).Append(space);
            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0) _text.Append(", ");
                foreach (var comment in items[i].Old?.Leading ?? [])
                    if (comment.StartsWith("/*")) _text.Append(comment).Append(' ');
                Item(items[i].Next, items[i].Old, "", inline: true);
            }

            _text.Append(space).Append(close);
        }

        private void Lines(List<(SourceItem Next, SourceItem? Old)> items, SourceSyntax? old, string indent, char open, char close)
        {
            var inner = indent + Indent;
            _text.Append(open);
            if (old?.AfterOpen is { } afterOpen) _text.Append(' ').Append(afterOpen);
            _text.Append(newLine);
            for (var i = 0; i < items.Count; i++)
            {
                var (next, before) = items[i];
                foreach (var line in before?.Leading ?? []) Line(line, inner);
                _text.Append(inner);
                Item(next, before, inner, inline: false);
                if (i < items.Count - 1) _text.Append(',');
                if (before?.Trailing is { } trailing) _text.Append(' ').Append(trailing);
                _text.Append(newLine);
            }

            foreach (var line in old?.Tail ?? []) Line(line, inner);
            _text.Append(indent).Append(close);
        }

        private void Item(SourceItem next, SourceItem? old, string indent, bool inline)
        {
            // The old name comes with its colon and the spaces after it, which may line values up.
            if (next.Name is not null) _text.Append(old?.NameText ?? next.NameText.TrimEnd() + " ");
            Value(next.Value, old?.Value, indent, inline);
        }

        private void Line(string line, string indent)
        {
            if (line.Length > 0) _text.Append(indent).Append(line);
            _text.Append(newLine);
        }

        /// <summary>Copies old text, moved from the depth it was at to <paramref name="indent"/>.</summary>
        private void Copy(SourceSyntax old, string indent)
        {
            var lines = old.Text.Split('\n');
            _text.Append(lines[0].TrimEnd('\r'));
            foreach (var raw in lines.AsSpan(1))
            {
                var line = raw.TrimEnd('\r');
                _text.Append(newLine);
                if (string.IsNullOrWhiteSpace(line)) continue;
                var depth = 0;
                while (depth < old.Column && depth < line.Length && line[depth] is ' ' or '\t') depth++;
                _text.Append(indent).Append(line.AsSpan(depth));
            }
        }

        /// <summary>
        /// The old members in their old order, then each new one after the member it follows in <paramref name="next"/>.
        /// </summary>
        private static List<(SourceItem, SourceItem?)> MatchMembers(SourceSyntax next, SourceSyntax? old)
        {
            List<(SourceItem Next, SourceItem? Old)> result = [];
            foreach (var member in old?.Items ?? [])
                if (Find(next, member.Name!) is { } kept) result.Add((kept, member));

            for (var i = 0; i < next.Items.Count; i++)
            {
                var member = next.Items[i];
                if (old is not null && Find(old, member.Name!) is not null) continue;
                var previous = i == 0 ? -1 : result.FindIndex(pair => pair.Next == next.Items[i - 1]);
                result.Insert(previous + 1, (member, null));
            }

            return result;

            static SourceItem? Find(SourceSyntax syntax, string name) =>
                syntax.Items.Find(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        private static List<(SourceItem, SourceItem?)> MatchElements(SourceSyntax next, SourceSyntax? old)
        {
            var matches = new SourceItem?[next.Items.Count];
            if (old is not null)
            {
                var free = new List<SourceItem?>(old.Items);
                Match((element, i) => free.FindIndex(o => o is not null && element.Value.SameValue(o.Value)));
                Match((element, i) => element.Value.ElementName is { } name
                    ? free.FindIndex(o => o?.Value.ElementName == name)
                    : -1);
                Match((element, i) => i < free.Count && free[i] is not null ? i : -1);

                void Match(Func<SourceItem, i32, i32> find)
                {
                    for (var i = 0; i < matches.Length; i++)
                    {
                        if (matches[i] is not null || find(next.Items[i], i) is not (>= 0 and var at)) continue;
                        (matches[i], free[at]) = (free[at], null);
                    }
                }
            }

            return [.. next.Items.Select((element, i) => (element, matches[i]))];
        }

        private static bool FitsOnLine(SourceSyntax value) => value.Text.Length + 2 * value.CountItems() <= MaxInlineWidth;
    }
}

/// <summary>A member of an object or an element of a list, with the comments that belong to it.</summary>
/// <param name="Name">Null for elements.</param>
/// <param name="NameText">From the name to the value, as written.</param>
/// <param name="Leading">The comment lines above it, and an empty one for each blank line.</param>
/// <param name="Trailing">The comment after it on its line.</param>
internal sealed record SourceItem(string? Name, string NameText, SourceSyntax Value, List<string> Leading)
{
    public string? Trailing { get; set; }
}

/// <summary>A JSON value and where in its text it, its parts and the comments between them are.</summary>
internal sealed class SourceSyntax
{
    private SourceSyntax(JsonValueKind kind) => Kind = kind;

    public JsonValueKind Kind { get; }
    public string Text { get; private set; } = "";

    /// <summary>How far the line it starts on is indented.</summary>
    public i32 Column { get; private set; }

    public List<SourceItem> Items { get; } = [];

    /// <summary>The comment right after the opening bracket.</summary>
    public string? AfterOpen { get; private set; }

    /// <summary>Comment lines after the last item.</summary>
    public List<string> Tail { get; private set; } = [];

    /// <summary>Comment lines around the whole document; only the root has them.</summary>
    public List<string> Before { get; private set; } = [];
    public List<string> After { get; private set; } = [];

    public bool IsMultiline => Text.Contains('\n');

    public string? ElementName => Kind == JsonValueKind.Object &&
                                  Items.Find(item => item.Name == "name") is { Value.Kind: JsonValueKind.String } name
        ? name.Value.Text
        : null;

    public static SourceSyntax Parse(string text)
    {
        var parser = new Parser(text.TrimStart('\uFEFF'));
        return parser.Document();
    }

    /// <summary>Whether a list of objects is somewhere in it, such as a node's children.</summary>
    public bool HoldsObjectLists => Kind == JsonValueKind.Array && Items.Exists(item => item.Value.Kind == JsonValueKind.Object) ||
                                    Items.Exists(item => item.Value.HoldsObjectLists);

    public i32 CountItems() => Items.Count + Items.Sum(item => item.Value.CountItems());

    /// <summary>Whether both mean the same; comments, layout, member order and how a number is written don't count.</summary>
    public bool SameValue(SourceSyntax other)
    {
        if (Kind != other.Kind) return false;
        switch (Kind)
        {
            case JsonValueKind.Object:
                return Items.Count == other.Items.Count && Items.All(item =>
                    other.Items.Find(o => string.Equals(o.Name, item.Name, StringComparison.OrdinalIgnoreCase)) is { } match &&
                    item.Value.SameValue(match.Value));
            case JsonValueKind.Array:
                return Items.Count == other.Items.Count &&
                       Items.Zip(other.Items).All(pair => pair.First.Value.SameValue(pair.Second.Value));
            case JsonValueKind.Number:
                return Text == other.Text || SameNumber(Text, other.Text);
            case JsonValueKind.String:
                return Text == other.Text || Unquote(Text) == Unquote(other.Text);
            default:
                return true;
        }
    }

    /// <summary>Fractions went through an <c>f32</c> in the editor; whole numbers, such as seeds, didn't.</summary>
    private static bool SameNumber(string a, string b)
    {
        var x = f64.Parse(a, CultureInfo.InvariantCulture);
        var y = f64.Parse(b, CultureInfo.InvariantCulture);
        return x == y || ((f64.IsInteger(x) && f64.IsInteger(y)) == false && (f32)x == (f32)y);
    }

    private static string Unquote(string text) => JsonSerializer.Deserialize<string>(text)!;

    private sealed class Parser(string text)
    {
        private i32 _at;

        public SourceSyntax Document()
        {
            var (_, before) = Comments(sameLine: false);
            var root = Value();
            var (trailing, after) = Comments(sameLine: true);
            if (_at < text.Length) throw Error("the end of the file");
            root.Before = before;
            root.After = trailing is null ? after : [trailing, .. after];
            while (root.After is [.., ""]) root.After.RemoveAt(root.After.Count - 1);
            return root;
        }

        private SourceSyntax Value()
        {
            var start = _at;
            var c = _at < text.Length ? text[_at] : '\0';
            var value = c switch
            {
                '{' => Container(JsonValueKind.Object, '}'),
                '[' => Container(JsonValueKind.Array, ']'),
                '"' => Scalar(JsonValueKind.String, String),
                't' => Scalar(JsonValueKind.True, () => Word("true")),
                'f' => Scalar(JsonValueKind.False, () => Word("false")),
                'n' => Scalar(JsonValueKind.Null, () => Word("null")),
                '-' or (>= '0' and <= '9') => Scalar(JsonValueKind.Number, Number),
                _ => throw Error("a value"),
            };
            value.Text = text[start.._at];
            var line = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
            while (line + value.Column < start && text[line + value.Column] is ' ' or '\t') value.Column++;
            return value;
        }

        private SourceSyntax Container(JsonValueKind kind, char close)
        {
            var result = new SourceSyntax(kind);
            _at++;
            var (afterOpen, leading) = Comments(sameLine: true);
            result.AfterOpen = afterOpen;
            while (_at < text.Length && text[_at] != close)
            {
                var item = Item(kind == JsonValueKind.Object, leading);
                result.Items.Add(item);
                (item.Trailing, leading) = Comments(sameLine: true);
                if (_at < text.Length && text[_at] == ',')
                {
                    _at++;
                    var (trailing, more) = Comments(sameLine: true);
                    item.Trailing ??= trailing;
                    leading.AddRange(more);
                }
                else if (_at >= text.Length || text[_at] != close)
                {
                    throw Error($"',' or '{close}'");
                }
            }

            if (_at >= text.Length) throw Error($"'{close}'");
            _at++;
            result.Tail = leading;
            return result;
        }

        private SourceItem Item(bool member, List<string> leading)
        {
            if (!member) return new SourceItem(null, "", Value(), leading);
            var start = _at;
            if (_at >= text.Length || text[_at] != '"') throw Error("a member name");
            String();
            var name = Unquote(text[start.._at]);
            Blanks();
            if (_at >= text.Length || text[_at] != ':') throw Error("':'");
            _at++;
            Blanks();
            return new SourceItem(name, text[start.._at], Value(), leading);
        }

        private static SourceSyntax Scalar(JsonValueKind kind, Action read)
        {
            read();
            return new SourceSyntax(kind);
        }

        private void String()
        {
            for (_at++; _at < text.Length && text[_at] != '"'; _at++)
                if (text[_at] == '\\') _at++;
            if (_at >= text.Length) throw Error("'\"'");
            _at++;
        }

        private void Word(string word)
        {
            if (string.CompareOrdinal(text, _at, word, 0, word.Length) != 0) throw Error(word);
            _at += word.Length;
        }

        private void Number()
        {
            while (_at < text.Length && (char.IsAsciiDigit(text[_at]) || text[_at] is '-' or '+' or '.' or 'e' or 'E')) _at++;
        }

        private void Blanks()
        {
            while (_at < text.Length && char.IsWhiteSpace(text[_at])) _at++;
        }

        /// <summary>Skips to the next token.</summary>
        /// <param name="sameLine">Whether a comment before the next line break belongs to what came before.</param>
        private (string? Trailing, List<string> Lines) Comments(bool sameLine)
        {
            string? trailing = null;
            List<string> lines = [];
            var breaks = 0;
            while (_at < text.Length)
            {
                if (text[_at] == '\n')
                {
                    sameLine = false;
                    if (++breaks == 2) lines.Add("");
                    _at++;
                }
                else if (char.IsWhiteSpace(text[_at]))
                {
                    _at++;
                }
                else if (text[_at] == '/')
                {
                    var column = _at - text.LastIndexOf('\n', _at) - 1;
                    var comment = Comment();
                    // A block comment with the next token still on its line belongs to that.
                    if (sameLine && (comment.StartsWith("//") || EndsLine())) trailing = comment;
                    else lines.AddRange(comment.Split('\n').Select((line, i) =>
                        i == 0 ? line.TrimEnd() : Dedented(line.TrimEnd(), column)));
                    breaks = 0;
                }
                else
                {
                    break;
                }
            }

            return (trailing, lines);
        }

        private static string Dedented(string line, i32 columns)
        {
            var blanks = line.Length - line.TrimStart().Length;
            return line[Math.Min(blanks, columns)..];
        }

        private bool EndsLine()
        {
            var at = _at;
            while (at < text.Length && text[at] is ' ' or '\t' or '\r') at++;
            return at >= text.Length || text[at] == '\n';
        }

        private string Comment()
        {
            var start = _at;
            var block = string.CompareOrdinal(text, _at, "/*", 0, 2) == 0;
            if (!block && string.CompareOrdinal(text, _at, "//", 0, 2) != 0) throw Error("a comment");
            var end = text.IndexOf(block ? "*/" : "\n", _at + 2, StringComparison.Ordinal);
            if (end < 0) _at = block ? throw Error("'*/'") : text.Length;
            else _at = block ? end + 2 : end;
            return text[start.._at].TrimEnd();
        }

        private JsonException Error(string expected)
        {
            var line = text.AsSpan(0, Math.Min(_at, text.Length)).Count('\n') + 1;
            return new JsonException($"Line {line}: expected {expected}.");
        }
    }
}
