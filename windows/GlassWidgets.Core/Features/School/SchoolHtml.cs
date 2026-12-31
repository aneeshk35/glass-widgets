using System.Globalization;
using System.Text;

namespace GlassWidgets.Features.School;

/// <summary>A small, forgiving HTML reader: enough of a tree to find tables in a server-made page. Never runs scripts, never
/// fetches anything.</summary>
public static class SchoolHtml
{
    public sealed class Node(string tag, Dictionary<string, string>? attributes = null, string text = "")
    {
        private static readonly char[] Spaces = [' ', '\t', '\r', '\n', '\f', '\v'];

        /// <summary>Lower case. Empty for a piece of text.</summary>
        public string Tag { get; } = tag;
        public string Text { get; } = text;
        internal List<Node> Children { get; } = [];
        public IReadOnlyList<Node> Inside => Children;

        /// <summary>An attribute's value, or null when it isn't there.</summary>
        public string? this[string name] => attributes?.GetValueOrDefault(name);
        public string Id => this["id"] ?? "";
        public bool Has(string cssClass) => (this["class"] ?? "").Split(Spaces, StringSplitOptions.RemoveEmptyEntries).Contains(cssClass);
        public bool Hidden => this["hidden"] != null || string.Concat((this["style"] ?? "").Where(c => !char.IsWhiteSpace(c))).Contains("display:none", StringComparison.OrdinalIgnoreCase);

        /// <summary>Everything inside that matches, in page order. Doesn't look inside `stop` tags.</summary>
        public IEnumerable<Node> All(Func<Node, bool> test, params string[] stop)
        {
            var stack = new Stack<Node>();
            void Push(Node n) { for (var i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]); }
            Push(this);
            while (stack.TryPop(out var n))
            {
                if (n.Tag.Length == 0) continue;
                if (test(n)) yield return n;
                if (!stop.Contains(n.Tag)) Push(n);
            }
        }

        public Node? First(Func<Node, bool> test) => All(test).FirstOrDefault();

        /// <summary>The words a person would see, with single spaces.</summary>
        public string VisibleText
        {
            get
            {
                var all = new StringBuilder();
                var stack = new Stack<Node>();
                void Push(Node n) { for (var i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]); }
                Push(this);
                while (stack.TryPop(out var n))
                {
                    if (n.Tag.Length == 0) { all.Append(n.Text); continue; }
                    if (n.Hidden) continue;
                    all.Append(' ');
                    Push(n);
                }
                // Splitting on nothing means on any white space, the no-break kind included.
                return string.Join(' ', all.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            }
        }
    }

    /// <summary>A page nested deeper than any real one is flattened, so nothing here can run away.</summary>
    private const int Deepest = 400;

    private static readonly HashSet<string> Void = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"];
    /// <summary>Opening one of these closes the ones listed, up to the nearest table or list.</summary>
    private static readonly Dictionary<string, string[]> Closes = new()
    {
        ["td"] = ["td", "th"], ["th"] = ["td", "th"], ["tr"] = ["tr", "td", "th"], ["tbody"] = ["tbody", "thead", "tr", "td", "th"], ["option"] = ["option"], ["li"] = ["li"],
    };
    private static readonly HashSet<string> Fences = ["table", "ul", "ol", "select"];

    public static Node Parse(string html) => Parse(Encoding.UTF8.GetBytes(html));

    public static Node Parse(byte[] b)
    {
        var root = new Node("html-root");
        var open = new List<Node> { root };
        int i = 0, textStart = 0;

        string Slice(int from, int to) => Encoding.UTF8.GetString(b, from, Math.Max(0, Math.Min(to, b.Length) - from));
        void AddText(int end) { if (end > textStart && open.Count < Deepest) open[^1].Children.Add(new Node("", text: Decode(Slice(textStart, end)))); }
        // Where `s` (lower case) starts, or -1.
        int Find(string s, int from)
        {
            for (var j = from; j <= b.Length - s.Length; j++)
            {
                var k = 0;
                while (k < s.Length && Lower(b[j + k]) == s[k]) k++;
                if (k == s.Length) return j;
            }
            return -1;
        }
        int After(string s, int from) => Find(s, from) is >= 0 and var at ? at + s.Length : b.Length;

        while (i < b.Length)
        {
            if (b[i] != '<' || i + 1 >= b.Length) { i++; continue; }
            if (b[i + 1] is (byte)'!' or (byte)'?')
            {
                AddText(i);
                textStart = i = i + 3 < b.Length && b[i + 2] == '-' && b[i + 3] == '-' ? After("-->", i + 4) : After(">", i);
                continue;
            }
            var closing = b[i + 1] == '/';
            var j = i + (closing ? 2 : 1);
            if (j >= b.Length || Lower(b[j]) is not (>= (byte)'a' and <= (byte)'z')) { i++; continue; }
            AddText(i);
            var nameStart = j;
            while (j < b.Length && !IsSpace(b[j]) && b[j] != '>' && b[j] != '/') j++;
            var tag = Slice(nameStart, j).ToLowerInvariant();
            var attributes = new Dictionary<string, string>();
            // Attributes, with > allowed inside quotes.
            while (j < b.Length && b[j] != '>')
            {
                if (IsSpace(b[j]) || b[j] == '/') { j++; continue; }
                var s = j;
                while (j < b.Length && !IsSpace(b[j]) && b[j] != '=' && b[j] != '>' && b[j] != '/') j++;
                if (j == s) { j++; continue; }
                var name = Slice(s, j).ToLowerInvariant();
                while (j < b.Length && IsSpace(b[j])) j++;
                var value = "";
                if (j < b.Length && b[j] == '=')
                {
                    j++;
                    while (j < b.Length && IsSpace(b[j])) j++;
                    if (j < b.Length && b[j] is (byte)'"' or (byte)'\'')
                    {
                        var quote = b[j];
                        var v = ++j;
                        while (j < b.Length && b[j] != quote) j++;
                        value = Slice(v, j);
                        j++;
                    }
                    else
                    {
                        var v = j;
                        while (j < b.Length && !IsSpace(b[j]) && b[j] != '>') j++;
                        value = Slice(v, j);
                    }
                }
                if (!closing) attributes.TryAdd(name, Decode(value));
            }
            textStart = i = Math.Min(j + 1, b.Length);

            if (closing)
            {
                // Ignore a stray close; never close past the table it's in.
                var k = open.Count - 1;
                while (k > 0 && open[k].Tag != tag)
                {
                    if (Fences.Contains(open[k].Tag) && Closes.ContainsKey(tag)) { k = 0; break; }
                    k--;
                }
                if (k > 0) open.RemoveRange(k, open.Count - k);
                continue;
            }
            if (tag is "script" or "style" or "noscript" or "template")
            {
                textStart = i = Find("</" + tag, i) is >= 0 and var end ? After(">", end) : b.Length;
                continue;
            }
            if (Closes.TryGetValue(tag, out var ends))
            {
                var cut = -1;
                for (var k = open.Count - 1; k > 0 && !Fences.Contains(open[k].Tag); k--) if (ends.Contains(open[k].Tag)) cut = k;
                if (cut > 0) open.RemoveRange(cut, open.Count - cut);
            }
            if (open.Count >= Deepest) continue;
            var node = new Node(tag, attributes);
            open[^1].Children.Add(node);
            if (!Void.Contains(tag)) open.Add(node);
        }
        AddText(b.Length);
        return root;
    }

    private static byte Lower(byte c) => c is >= (byte)'A' and <= (byte)'Z' ? (byte)(c + 32) : c;
    private static bool IsSpace(byte c) => c == 0x20 || c is >= 0x09 and <= 0x0D;

    private static readonly Dictionary<string, string> Named = new()
    {
        ["amp"] = "&", ["lt"] = "<", ["gt"] = ">", ["quot"] = "\"", ["apos"] = "'", ["nbsp"] = " ", ["ndash"] = "\u2013", ["mdash"] = "\u2014", ["rsquo"] = "\u2019", ["lsquo"] = "\u2018",
        ["rdquo"] = "\u201D", ["ldquo"] = "\u201C", ["hellip"] = "\u2026", ["eacute"] = "é", ["ntilde"] = "ñ", ["aacute"] = "á", ["iacute"] = "í", ["oacute"] = "ó", ["uacute"] = "ú",
    };

    /// <summary>"&amp;amp;" as "&amp;". What isn't known stays as it is.</summary>
    public static string Decode(string s)
    {
        if (!s.Contains('&')) return s;
        var all = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '&' && s.IndexOf(';', i + 1, Math.Min(12, s.Length - i - 1)) is >= 0 and var semi && Entity(s[(i + 1)..semi]) is { } value) { all.Append(value); i = semi; }
            else all.Append(s[i]);
        }
        return all.ToString();
    }

    private static string? Entity(string name)
    {
        if (!name.StartsWith('#')) return Named.GetValueOrDefault(name);
        var hex = name.Length > 1 && name[1] is 'x' or 'X';
        return uint.TryParse(name.AsSpan(hex ? 2 : 1), hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var code) && Rune.IsValid(code) ? new Rune(code).ToString() : null;
    }
}
