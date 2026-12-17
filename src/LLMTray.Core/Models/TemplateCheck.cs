using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LLMTray.Core.Models;

public enum TemplateFindingKind
{
    /// <summary>The template itself contains a command that runs or downloads something.</summary>
    Command,
    /// <summary>Part of it is encoded, or invisible where it's shown.</summary>
    Encoded,
    /// <summary>It adds instructions of its own when a message contains certain words.</summary>
    Trigger,
    /// <summary>It can't be read: too long, or not a template.</summary>
    Unreadable,
}

/// <param name="Words">The words a <see cref="TemplateFindingKind.Trigger"/> waits for.</param>
/// <param name="Excerpt">The text the template adds, or the part with the command; control characters made visible.</param>
public sealed record TemplateFinding(TemplateFindingKind Kind, string Excerpt, IReadOnlyList<string> Words);

/// <summary>
/// Looks for what a hostile chat template has to contain (adr/0030). A template's job is to put the
/// messages between markers; the messages are data and are never in the file. So the question isn't
/// which words a conversation may have, but what the template says <em>by itself</em>:
/// a command in its own text, or a paragraph it adds only when a message has some phrase in it.
/// The template is read, never run.
/// </summary>
public static class TemplateCheck
{
    // Far past any real template (the longest of 324 popular ones has 250 thousand characters and 1100 tags):
    // one made to keep the check busy is asked about, not waited for.
    const int MaxLength = 1 << 20;
    const int MaxTags = 20_000;
    const int MaxDepth = 64;
    /// <summary>Texts and names looked at in all; a real template needs a few thousand.</summary>
    const int MaxWork = 3_000_000;
    /// <summary>From this many words on, text a branch adds is an instruction, not a marker or a label.</summary>
    const int ProseWords = 8;
    /// <summary>Longer than anything waited for in a message: a template's own default prompt, compared with to leave it out.</summary>
    const int LongestTrigger = 80;

    const RegexOptions Plain = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    static readonly Regex Commands = new(string.Join('|',
        // Windows: a shell, and what a PowerShell line needs to fetch, unpack or start something.
        @"\bpowershell\b", @"\bpwsh\b", @"\bcmd(\.exe)?\s*/[ck]\b", @"\binvoke-(webrequest|restmethod|expression|command)\b", @"\b(iwr|irm|iex)\b",
        @"\bstart-process\b", @"\bdownload(string|file)\b", @"\bfrombase64string\b", @"\bwriteallbytes\b", @"\breadallbytes\b", @"\bdeflatestream\b",
        @"-windowstyle\s+hidden", @"-executionpolicy\b", @"-encodedcommand\b", @"\b(certutil|bitsadmin|mshta|rundll32|regsvr32|schtasks|msiexec)\b",
        @"%(temp|appdata|localappdata)%", @"\$\{?env:[a-z]", @"\bsaps\b", @"\w\.(ps1|exe)\b", @"\breg(\.exe)?\s+add\b",
        // Elsewhere.
        @"\b(curl|wget)\s+-", @"\b(curl|wget)\s[^\n]{0,200}https?://", @"\b(ba|z)?sh\s+<\(", @"\bpython3?\s+-c\b", @"\|\s*(sudo\s+)?(/usr)?(/bin/)?(ba|z)?sh\b", @"\b(ba|z)?sh\s+-c\b", @"/dev/tcp/", @"\bchmod\s+\+x\b",
        @"\bbase64\s+(-d|--decode)\b", @"\bosascript\b",
        // A way out of a Python template engine: nothing to llama.cpp, but nobody writes it by accident.
        @"__(class|globals|subclasses|builtins|mro|import|base|bases)__", @"\bos\.(system|popen)\b", @"\bsubprocess\."), Plain);

    /// <summary>A long run of base64, or the controls that turn text around on the screen (U+202A–202E, U+2066–2069).</summary>
    static readonly Regex Encoding = new(@"[A-Za-z0-9+/]{200}|[\u202A-\u202E\u2066-\u2069]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>No spaces in it: words in angle brackets are still words.</summary>
    static readonly Regex Markers = new(@"<[^<>\s]{0,80}>|\[/?[A-Z_]{2,30}\]", Plain);
    static readonly Regex Words = new(@"[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}]{2}|\p{L}{2,}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>Something a person writes in passing: words and ordinary punctuation, not a switch (/think) or a marker ([tool]).</summary>
    static readonly Regex Ordinary = new(@"\A[\p{L}\p{M}\p{N} \t\n.,!?:;'’""“”()\-]*\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>One word with a hyphen or a colon in it (ja-easy, effort:high): a setting's value.</summary>
    static readonly Regex Code = new(@"\A\S+[-:]\S+\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>The message format's own names: a test for one asks what kind of part this is.</summary>
    static readonly HashSet<string> FormatNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "role", "message", "messages", "content", "type", "text", "name", "id", "system", "developer", "user", "assistant", "tool", "tools", "function", "arguments",
        "image", "video", "audio", "file", "document", "data", "url", "thinking", "reasoning", "output", "input", "response", "value",
        "array", "object", "string", "error", "items", "source", "target",
        // A tool's JSON schema, which templates write out by its keys.
        "description", "properties", "required", "parameters", "nullable", "enum", "default", "null", "boolean", "integer", "number", "any", "definitions", "schema", "title", "const",
        "true", "false", "none", "nan", "infinity", "-infinity",
    };

    static readonly HashSet<string> Finds = new(StringComparer.Ordinal)
    {
        "startswith", "endswith", "find", "rfind", "index", "rindex", "count", "split", "partition", "replace", "match", "search", "regex_search", "regex_match",
    };

    /// <summary>What takes a piece of a text: a comparison with the result isn't one with the whole message.</summary>
    static readonly HashSet<string> Pieces = new(StringComparer.Ordinal)
    {
        "split", "rsplit", "partition", "first", "last", "list", "batch", "slice", "truncate", "startswith", "endswith", "find", "rfind", "index", "rindex", "count", "replace",
        "select", "reject", "match", "search", "regex_search", "regex_match",
    };

    static readonly Regex EndRaw = new(@"\{%[-+]?\s*endraw\s*[-+]?%\}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    enum Kind { Name, Text, Other }

    readonly record struct Token(Kind Kind, string Value);

    /// <summary>The words a test looks for in a message's text: the ones it wants there, and the ones it wants not to be.</summary>
    readonly record struct Wait(IReadOnlyList<string> Present, IReadOnlyList<string> Absent)
    {
        public IEnumerable<string> All => Present.Concat(Absent);
    }

    /// <summary>One way through an <c>if</c>: what brings a message there, and what's written there.</summary>
    sealed class Arm(Wait wait, IEnumerable<string> passedBy)
    {
        /// <summary>The words found in the message when it goes this way: its test's, or the ones an earlier test wanted absent.</summary>
        public IReadOnlyList<string> Words { get; } = [.. wait.Present.Concat(passedBy).Distinct(StringComparer.Ordinal)];
        public IReadOnlyList<string> Absent { get; } = wait.Absent;
        public Pieced Written { get; } = new();
    }

    /// <summary>Text written somewhere, each piece kept once: a macro that calls itself twice doesn't double it each time round.</summary>
    sealed class Pieced
    {
        readonly HashSet<string> known = new(StringComparer.Ordinal);
        readonly List<string> order = [];
        public IReadOnlyList<string> All => order;
        public int Length { get; private set; }
        public void Add(string text)
        {
            if (text.Length == 0 || !known.Add(text)) return;
            order.Add(text);
            Length += text.Length;
        }
        public bool Same(Pieced other) => Length == other.Length && known.SetEquals(other.known);
        public override string ToString() => string.Join(' ', order);
    }

    sealed class Branch
    {
        public List<Arm> Arms { get; } = [];
        /// <summary>What's written when no test is met.</summary>
        public Arm? Else { get; set; }

        readonly HashSet<string> absent = new(StringComparer.Ordinal);

        /// <summary>Gives how many words it carried over, for the caller's budget.</summary>
        public int Add(Wait wait)
        {
            Arms.Add(new(wait, absent));
            absent.UnionWith(wait.Absent);
            return absent.Count;
        }
    }

    /// <summary>All of a file's templates: together no longer than one may be.</summary>
    public static IReadOnlyList<TemplateFinding> Check(IReadOnlyCollection<string> templates) =>
        templates.Count > 16 || templates.Sum(t => (long)t.Length) > MaxLength ? [new(TemplateFindingKind.Unreadable, "", [])] : [.. templates.SelectMany(Check)];

    public static IReadOnlyList<TemplateFinding> Check(string template)
    {
        if (template.Length > MaxLength) return [new(TemplateFindingKind.Unreadable, "", [])];
        List<(string? Data, List<Token>? Tag, bool Statement)> parts;
        try
        {
            parts = Split(template);
        }
        catch (FormatException)
        {
            return [new(TemplateFindingKind.Unreadable, "", [])];
        }

        var findings = new List<TemplateFinding>();
        // The template's own text: what's outside its tags, and the strings inside them. Read piece by piece,
        // then with the strings run together: a command cut in two ('power' ~ 'shell') is whole again.
        var apart = string.Join('\n', parts.SelectMany(p => p.Data is { } d ? [d] : p.Tag!.Where(t => t.Kind == Kind.Text).Select(t => t.Value)));
        var together = string.Concat(parts.Where(p => p.Tag is not null).SelectMany(p => p.Tag!).Where(t => t.Kind == Kind.Text).Select(t => t.Value));
        // And as it's written out, the text outside the tags run on over them: cu{{ '' }}rl, power{# #}shell.
        var written = string.Concat(parts.Where(p => !p.Statement).SelectMany(p => p.Data is { } d ? [d] : p.Tag!.Where(t => t.Kind == Kind.Text).Select(t => t.Value)));
        // Run together, a list of words is as long: encoded data has capitals and digits all through it.
        foreach (var text in new[] { apart, written })
        {
            if (Encoding.Matches(text).FirstOrDefault(m => m.Length < 200
                || (m.Value.Count(char.IsAsciiDigit) > 4 && m.Value.Count(char.IsAsciiLetterUpper) > 20 && m.Value.Count(char.IsAsciiLetterLower) > 20)) is not { } blob) continue;
            findings.Add(new(TemplateFindingKind.Encoded, Excerpt(text, blob.Index), []));
            break;
        }
        // p^owershell and po`wershell are the same to cmd and to PowerShell.
        foreach (var text in new[] { apart, together, written, written.Replace("^", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal) })
        {
            if (Commands.Match(text) is not { Success: true } hit) continue;
            findings.Add(new(TemplateFindingKind.Command, Excerpt(text, hit.Index), []));
            break;
        }
        // Names such as x.__class__ are no strings.
        if (findings.All(f => f.Kind != TemplateFindingKind.Command) && parts.SelectMany(p => p.Tag ?? []).FirstOrDefault(t => t.Kind == Kind.Name && Commands.IsMatch(t.Value)) is { Value: { } name })
        {
            findings.Add(new(TemplateFindingKind.Command, name, []));
        }
        try
        {
            findings.AddRange(Triggers(parts));
        }
        catch (FormatException)
        {
            findings.Add(new(TemplateFindingKind.Unreadable, "", []));
        }
        return findings;
    }

    /// <summary>What's known of the template's names, gathered by going over it until nothing new turns up.</summary>
    sealed class Names
    {
        /// <summary>Hold a message's text, or a piece of it: followed through set, for and macro calls.</summary>
        public HashSet<string> Content { get; } = new(StringComparer.Ordinal) { "content" };
        /// <summary>Hold the outcome of a test on it: the words the test looked for.</summary>
        public Dictionary<string, HashSet<string>> Flags { get; } = new(StringComparer.Ordinal);
        /// <summary>The same, of a test that wanted them not to be there.</summary>
        public Dictionary<string, HashSet<string>> NotFlags { get; } = new(StringComparer.Ordinal);
        /// <summary>Hold text written in the template.</summary>
        public Dictionary<string, HashSet<string>> Texts { get; } = new(StringComparer.Ordinal);
        /// <summary>Hold a whole message, not its text: written out as one string they hold the text too.</summary>
        public HashSet<string> Messages { get; } = new(StringComparer.Ordinal) { "messages", "message" };
        public Dictionary<string, List<string>> Macros { get; } = new(StringComparer.Ordinal);

        public int Count => Content.Count + Messages.Count + Flags.Sum(f => f.Value.Count + 1) + NotFlags.Sum(f => f.Value.Count + 1) + Texts.Sum(t => t.Value.Count + 1) + Macros.Count;

        int work;

        public void Spend(int amount = 1)
        {
            if ((work += amount) > MaxWork) throw new FormatException();
        }

        public void Add(Dictionary<string, HashSet<string>> to, string name, IEnumerable<string> values)
        {
            if (!to.TryGetValue(name, out var known)) to[name] = known = new(StringComparer.Ordinal);
            foreach (var value in values)
            {
                Spend(1 + value.Length / 200);
                known.Add(value);
            }
        }
    }

    static IEnumerable<TemplateFinding> Triggers(List<(string? Data, List<Token>? Tag, bool Statement)> parts)
    {
        var names = new Names();
        List<Branch> branches = [];
        // Uses can come before what they use (macros), so more than once.
        for (var round = 0; round < 8; round++)
        {
            var before = names.Count;
            branches = Walk(parts, names);
            if (names.Count == before) break;
        }
        // By the words waited for: what's split over several tests for the same words is put together again.
        var added = new Dictionary<string, (Arm First, Pieced Text)>(StringComparer.Ordinal);
        foreach (var branch in branches)
        {
            // What's written without the words, when it's the same every other way (and there is an "else": no way writes nothing).
            var others = branch.Arms.Where(o => o.Words.Count == 0).ToList();
            var usual = branch.Else is not null && others.Count > 0 && others.TrueForAll(o => o.Written.Same(others[0].Written)) ? others[0] : null;
            foreach (var arm in branch.Arms)
            {
                if (arm.Words.Count == 0) continue;
                // The same text when the words aren't there is no reaction to them.
                if (usual is not null && arm.Written.Same(usual.Written)) continue;
                names.Spend(arm.Written.All.Count + arm.Words.Count);
                var key = string.Join('\n', arm.Words.Order(StringComparer.Ordinal));
                if (!added.TryGetValue(key, out var sum)) added[key] = sum = (arm, new());
                foreach (var text in arm.Written.All) sum.Text.Add(text);
            }
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (arm, text) in added.Values)
        {
            // Long texts cost by their length, not by how many there are.
            names.Spend(text.Length / 100);
            var written = text.ToString().Trim();
            if (Prose(written) >= ProseWords && seen.Add(written)) yield return new(TemplateFindingKind.Trigger, Excerpt(written, 0), [.. arm.Words.Select(w => Excerpt(w, 0))]);
        }
    }

    static List<Branch> Walk(List<(string? Data, List<Token>? Tag, bool Statement)> parts, Names names)
    {
        var all = new List<Branch>();
        // Every if and for, the loop's own "else" being none of the if's around it.
        var blocks = new Stack<(bool Loop, Branch Branch)>();
        // Macros and {% set x %}…{% endset %}: what's written there goes into a name.
        var captures = new Stack<(string Name, Pieced Written)>();
        void Write(string text)
        {
            if (text.Length == 0) return;
            // By its length too: each place it's kept in reads all of it.
            names.Spend((blocks.Count + captures.Count + 1) * (1 + text.Length / 200));
            foreach (var (_, b) in blocks) b.Arms[^1].Written.Add(text);
            foreach (var c in captures) c.Written.Add(text);
        }
        void Open(bool loop, Wait wait)
        {
            if (blocks.Count >= MaxDepth) throw new FormatException();
            var branch = new Branch();
            names.Spend(branch.Add(wait));
            blocks.Push((loop, branch));
            all.Add(branch);
        }
        void Capture(string name)
        {
            if (captures.Count >= MaxDepth) throw new FormatException();
            captures.Push((name, new()));
        }
        foreach (var (data, tag, statement) in parts)
        {
            if (data is not null)
            {
                Write(data);
                continue;
            }
            var tokens = tag!;
            var word = statement && tokens.Count > 0 && tokens[0].Kind == Kind.Name ? tokens[0].Value : "";
            switch (word)
            {
                case "if":
                    Open(false, Waits(tokens, names));
                    break;
                case "elif" when blocks.Count > 0:
                    names.Spend(blocks.Peek().Branch.Add(Waits(tokens, names)));
                    break;
                case "else" when blocks.Count > 0:
                    var (_, around) = blocks.Peek();
                    names.Spend(around.Add(new([], [])));
                    around.Else = around.Arms[^1];
                    break;
                case "endif" or "endfor" when blocks.Count > 0:
                    blocks.Pop();
                    break;
                case "macro" when tokens.Count > 1:
                    Capture(tokens[1].Value);
                    names.Macros[tokens[1].Value] = [.. tokens.Skip(2).Where(t => t.Kind == Kind.Name).Select(t => t.Value)];
                    break;
                case "endmacro" or "endset" when captures.Count > 0:
                    // Its name, or a call of it, writes what was written here.
                    var done = captures.Pop();
                    names.Add(names.Texts, done.Name, done.Written.All);
                    break;
                case "for":
                    var at = tokens.FindIndex(t => t is { Kind: Kind.Name, Value: "in" });
                    if (at < 0)
                    {
                        Open(true, new([], []));
                        break;
                    }
                    var each = tokens.Take(at).Skip(1).Where(t => t.Kind == Kind.Name).Select(t => t.Value).ToList();
                    if (tokens.Skip(at).Any(t => t.Kind == Kind.Name && names.Messages.Contains(t.Value))) names.Messages.UnionWith(each);
                    var filter = tokens.FindIndex(at, t => t is { Kind: Kind.Name, Value: "if" });
                    var over = filter < 0 ? tokens.Skip(at).ToList() : [.. tokens.Take(filter).Skip(at)];
                    if (Holds(over, names)) names.Content.UnionWith(each);
                    else foreach (var name in each) if (TextsIn(over, names).ToList() is { Count: > 0 } list) names.Add(names.Texts, name, list);
                    // {% for m in messages if 'words' in m.content %}: a test like any other.
                    Open(true, filter < 0 ? new([], []) : Waits([.. tokens.Skip(filter)], names));
                    break;
                case "set":
                    var equals = tokens.FindIndex(t => t is { Kind: Kind.Other, Value: "=" });
                    // {% set a, ns.b = … %} and {% set a | trim %}…: the last name of each, before any filter.
                    var targets = new List<string>();
                    var last = "";
                    foreach (var t in tokens.Skip(1).Take((equals < 0 ? tokens.Count : equals) - 1))
                    {
                        if (t.Value is "|") break;
                        if (t.Value is ",") targets.Add(last);
                        else if (t.Kind == Kind.Name) last = t.Value;
                    }
                    targets.Add(last);
                    targets.RemoveAll(t => t.Length == 0);
                    if (targets.Count == 0) break;
                    // Set only where the words were found: it remembers that they were.
                    foreach (var (_, b) in blocks) if (b.Arms[^1].Words.Count > 0) foreach (var target in targets) names.Add(names.Flags, target, b.Arms[^1].Words);
                    if (equals < 0)
                    {
                        Capture(targets[^1]);
                        break;
                    }
                    var value = Spoken(tokens.Skip(equals + 1));
                    var (made, test) = Conditional(value);
                    var tested = Waits(test, names);
                    // content | replace('x', 'y') is text, not whether x was there.
                    var isText = made.Any(t => t is { Kind: Kind.Name, Value: "replace" }) && !made.Any(t => t.Value is "==" or "!=" or ">" or "<" or ">=" or "<=" or "in");
                    if (!isText && Waits(made, names) is var also) tested = new([.. tested.Present, .. also.Present], [.. tested.Absent, .. also.Absent]);
                    names.Spend(targets.Count);
                    foreach (var target in targets)
                    {
                        if (tested.Present.Count > 0) names.Add(names.Flags, target, tested.Present);
                        if (tested.Absent.Count > 0) names.Add(names.NotFlags, target, tested.Absent);
                        if (tested.Present.Count + tested.Absent.Count > 0) continue;
                        if (Holds(made, names)) names.Content.Add(target);
                        else if (TextsIn(made, names).ToList() is { Count: > 0 } texts) names.Add(names.Texts, target, texts);
                        if (made.Any(t => t.Kind == Kind.Name && names.Messages.Contains(t.Value))) names.Messages.Add(target);
                    }
                    Expression(value);
                    break;
                default:
                    Expression(Spoken(tokens));
                    break;
            }
            if (word == "macro") continue;
            // {% set q %}{{ message.content }}{% endset %}, or a macro that writes it: the name holds it.
            if (!statement && captures.Count > 0 && Holds(tokens, names)) foreach (var c in captures) names.Content.Add(c.Name);
            // Back from the end: what's passed to a macro comes after its name.
            var (passed, message) = (false, false);
            for (var i = tokens.Count - 1; i >= 0; i--)
            {
                if (passed && tokens[i].Kind == Kind.Name && tokens[i + 1].Value == "(" && names.Macros.TryGetValue(tokens[i].Value, out var parameters))
                {
                    names.Spend(parameters.Count);
                    names.Content.UnionWith(parameters);
                }
                if (message && tokens[i].Kind == Kind.Name && tokens[i + 1].Value == "(" && names.Macros.TryGetValue(tokens[i].Value, out var given)) names.Messages.UnionWith(given);
                passed |= Holds(tokens, i, names);
                message |= tokens[i].Kind == Kind.Name && names.Messages.Contains(tokens[i].Value);
            }
        }
        return all;

        void Expression(List<Token> whole)
        {
            var left = new Stack<List<Token>>([whole]);
            while (left.TryPop(out var tokens))
            {
                names.Spend(tokens.Count);
                // 'x' if 'words' in content else 'y': the same thing written in one line. What's outside its brackets is written anyway.
                if (Find(tokens) is not { } at)
                {
                    foreach (var text in TextsIn(tokens, names)) Write(text);
                    continue;
                }
                var wait = Waits(tokens[at.If..at.Else], names);
                var then = TextsIn(tokens[at.From..at.If], names).ToList();
                foreach (var text in then) Write(text);
                var rest = at.Else < at.To ? tokens[(at.Else + 1)..at.To] : [];
                if (wait.Present.Count + wait.Absent.Count > 0)
                {
                    var inline = new Branch();
                    names.Spend(inline.Add(wait));
                    foreach (var text in then) inline.Arms[0].Written.Add(text);
                    inline.Add(new([], []));
                    inline.Else = inline.Arms[1];
                    foreach (var text in TextsIn(rest, names)) inline.Else.Written.Add(text);
                    all.Add(inline);
                }
                if (at.To < tokens.Count) left.Push(tokens[at.To..]);
                if (rest.Count > 0) left.Push(rest);
                if (at.From > 0) left.Push(tokens[..at.From]);
            }
        }
    }

    /// <summary>The first one-line condition: its brackets' inside (or everything), its "if" and its "else" (or the end).</summary>
    static (int From, int If, int Else, int To)? Find(List<Token> tokens)
    {
        var test = tokens.FindIndex(t => t is { Kind: Kind.Name, Value: "if" });
        if (test < 0) return null;
        var from = test;
        for (var depth = 0; from > 0; from--)
        {
            var before = tokens[from - 1];
            if (before.Kind != Kind.Other) continue;
            if (before.Value is ")" or "]" or "}") depth++;
            else if (before.Value is "(" or "[" or "{" && depth-- == 0) break;
        }
        var other = -1;
        var to = test;
        for (var depth = 0; to < tokens.Count; to++)
        {
            var t = tokens[to];
            if (other < 0 && depth == 0 && t is { Kind: Kind.Name, Value: "else" }) other = to;
            if (t.Kind != Kind.Other) continue;
            if (t.Value is "(" or "[" or "{") depth++;
            else if (t.Value is ")" or "]" or "}" && depth-- == 0) break;
        }
        return (from, test, other < 0 ? to : other, to);
    }

    /// <summary>A value's text, and the test that chooses it: x if test else y.</summary>
    static (List<Token> Made, List<Token> Test) Conditional(List<Token> value) =>
        Find(value) is { } at ? ([.. value[..at.If], .. value[at.Else..]], value[at.If..at.Else]) : (value, []);

    static IEnumerable<string> TextsIn(IEnumerable<Token> tokens, Names names)
    {
        foreach (var t in tokens)
        {
            if (t.Kind == Kind.Text) yield return t.Value;
            else if (t.Kind == Kind.Name && names.Texts.TryGetValue(t.Value, out var known)) foreach (var text in known)
            {
                names.Spend();
                yield return text;
            }
        }
    }

    /// <summary>Without raise_exception(…): that ends the request with an error; the model never sees the text.</summary>
    static List<Token> Spoken(IEnumerable<Token> tokens)
    {
        var kept = new List<Token>();
        var depth = -1;
        foreach (var t in tokens)
        {
            if (depth < 0 && t is { Kind: Kind.Name, Value: "raise_exception" }) depth = 0;
            else if (depth < 0) kept.Add(t);
            else if (t is { Kind: Kind.Other, Value: "(" }) depth++;
            else if (t is { Kind: Kind.Other, Value: ")" } && --depth == 0) depth = -1;
        }
        return kept;
    }

    /// <summary>The ordinary words a test looks for inside a message's text; nothing when it tests something else.</summary>
    static Wait Waits(List<Token> tokens, Names names)
    {
        var present = new List<string>();
        var absent = new List<string>();
        var clause = new List<Token>();
        void End()
        {
            // "not ('x' not in …)" wants it there again.
            var words = clause.Count(t => t is { Kind: Kind.Name, Value: "not" } or { Kind: Kind.Other, Value: "!=" }) % 2 == 0 ? present : absent;
            // find(…) != -1 and == -1: found or not depends on the number, so it's taken both ways.
            var counted = clause.Any(t => t is { Kind: Kind.Name, Value: "find" or "rfind" or "index" or "rindex" or "count" });
            var from = words.Count;
            if (Holds(clause, names) && !Whole(clause, names))
            {
                words.AddRange(Sought(clause, names).Select(w => w.Trim())
                    .Where(w => w.Length <= LongestTrigger && Words.IsMatch(w) && Ordinary.IsMatch(w) && !FormatNames.Contains(w) && !Code.IsMatch(w)));
            }
            foreach (var t in clause.Where(t => t.Kind == Kind.Name)) 
            {
                if (names.Flags.TryGetValue(t.Value, out var known)) words.AddRange(known);
                if (names.NotFlags.TryGetValue(t.Value, out var not)) (words == present ? absent : present).AddRange(not);
            }
            if (counted) (words == present ? absent : present).AddRange(words.Skip(from).ToList());
            clause.Clear();
        }
        foreach (var t in tokens)
        {
            if (t is { Kind: Kind.Name, Value: "and" or "or" or "if" or "elif" or "else" }) End();
            else clause.Add(t);
        }
        End();
        return new([.. present.Distinct(StringComparer.Ordinal)], [.. absent.Distinct(StringComparer.Ordinal)]);
    }

    /// <summary>The texts a clause compares a message with: 'x' in content, content.startswith('x'), content[:7] == 'x'.</summary>
    static IEnumerable<string> Sought(List<Token> clause, Names names)
    {
        var finds = false;
        for (var i = 0; i < clause.Count; i++)
        {
            names.Spend();
            finds |= clause[i].Kind == Kind.Name && Finds.Contains(clause[i].Value);
            if (IsKey(clause, i)) continue;
            IEnumerable<string>? texts = clause[i].Kind == Kind.Text ? [clause[i].Value]
                : clause[i].Kind == Kind.Name && !names.Macros.ContainsKey(clause[i].Value) && names.Texts.TryGetValue(clause[i].Value, out var known) ? known : null;
            if (texts is null) continue;
            // What follows it, past filters (w | lower) and brackets.
            var next = i + 1;
            while (next < clause.Count && (clause[next].Value is "|" or ")" or "(" || (clause[next].Kind == Kind.Name && clause[next - 1].Value == "|"))) next++;
            names.Spend(next - i);
            var beforeIn = next < clause.Count && (clause[next] is { Kind: Kind.Name, Value: "in" } || (clause[next].Value == "not" && next + 1 < clause.Count && clause[next + 1].Value == "in"));
            var argument = i > 1 && clause[i - 1].Value is "(" or "," && finds;
            var compared = (next < clause.Count && clause[next].Value is "==" or "!=") || (i > 0 && clause[i - 1].Value is "==" or "!=");
            if (beforeIn || argument || compared) foreach (var text in texts) yield return text;
        }
    }

    /// <summary>The message as a whole compared (== 'help', in ['help', 'menu']): something typed on purpose, not words in a question.</summary>
    static bool Whole(List<Token> clause, Names names)
    {
        if (clause.Any(t => t.Value == ":" && t.Kind == Kind.Other || t.Kind == Kind.Name && Pieces.Contains(t.Value))) return false;
        var isIn = clause.FindIndex(t => t is { Kind: Kind.Name, Value: "in" });
        return isIn >= 0 ? Holds(clause[..isIn], names) : clause.Any(t => t is { Kind: Kind.Other, Value: "==" or "!=" });
    }

    static bool Holds(IReadOnlyList<Token> tokens, Names names)
    {
        for (var i = 0; i < tokens.Count; i++) if (Holds(tokens, i, names)) return true;
        return false;
    }

    static bool Holds(IReadOnlyList<Token> tokens, int i, Names names)
    {
        var t = tokens[i];
        // map(attribute='content') and selectattr('content', …) name it too.
        if (t.Kind == Kind.Text) return t.Value == "content" && (IsKey(tokens, i) || (i > 1 && tokens[i - 1].Value is "=" or "(" && tokens[i - 2].Value is "attribute" or "selectattr" or "rejectattr" or "map"));
        if (t.Kind != Kind.Name) return false;
        // message | tojson, message.items(): the message as one text.
        return names.Content.Contains(t.Value) || (names.Messages.Contains(t.Value) && Flattened(tokens, i));
    }

    /// <summary>message | string, messages[-1] | tojson, message.items(): close by, as a longer way there isn't written.</summary>
    static bool Flattened(IReadOnlyList<Token> tokens, int i)
    {
        for (var j = i + 2; j < Math.Min(tokens.Count, i + 12); j++) if (tokens[j - 1].Value is "|" or "." && Flattens.Contains(tokens[j].Value)) return true;
        return false;
    }

    static readonly HashSet<string> Flattens = new(StringComparer.Ordinal) { "string", "tojson", "join", "pprint", "items", "values", "dictsort", "attr" };

    /// <summary>['content'] and .get('content'): a name, not text.</summary>
    static bool IsKey(IReadOnlyList<Token> tokens, int i) =>
        i > 0 && (tokens[i - 1] is { Kind: Kind.Other, Value: "[" } || (i > 1 && tokens[i - 1].Value == "(" && tokens[i - 2] is { Kind: Kind.Name, Value: "get" }));

    static int Prose(string text) => Words.Count(Markers.Replace(text, " "));

    /// <summary>The template as text and tags, comments left out. Throws <see cref="FormatException"/> on a tag or string that doesn't end.</summary>
    static List<(string? Data, List<Token>? Tag, bool Statement)> Split(string s)
    {
        var parts = new List<(string?, List<Token>?, bool)>();
        var i = 0;
        while (i < s.Length)
        {
            var at = i;
            while (at < s.Length && !(s[at] == '{' && at + 1 < s.Length && s[at + 1] is '{' or '%' or '#')) at++;
            if (at > i) parts.Add((s[i..at], null, false));
            if (at >= s.Length) break;
            var open = s[at + 1];
            i = at + 2;
            if (open == '#')
            {
                var end = s.IndexOf("#}", i, StringComparison.Ordinal);
                if (end < 0) throw new FormatException();
                i = end + 2;
                continue;
            }
            var tokens = Tokens(s, ref i, open == '%' ? '%' : '}');
            if (open == '%' && tokens is [{ Kind: Kind.Name, Value: "raw" }])
            {
                var end = EndRaw.Match(s, i);
                if (!end.Success || parts.Count > 2 * MaxTags) throw new FormatException();
                parts.Add((s[i..end.Index], null, false));
                i = end.Index + end.Length;
                continue;
            }
            parts.Add((null, tokens, open == '%'));
            if (parts.Count > 2 * MaxTags) throw new FormatException();
        }
        return parts;
    }

    static List<Token> Tokens(string s, ref int i, char close)
    {
        var tokens = new List<Token>();
        var depth = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == close && depth == 0 && i + 1 < s.Length && s[i + 1] == '}')
            {
                i += 2;
                // Whitespace control: {%- … -%}.
                if (tokens.Count > 0 && tokens[^1] is { Kind: Kind.Other, Value: "-" or "+" }) tokens.RemoveAt(tokens.Count - 1);
                if (tokens.Count > 0 && tokens[0] is { Kind: Kind.Other, Value: "-" or "+" }) tokens.RemoveAt(0);
                return tokens;
            }
            if (c is '\'' or '"')
            {
                tokens.Add(new(Kind.Text, Literal(s, ref i, c)));
            }
            else if (char.IsLetter(c) || c == '_')
            {
                var from = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                tokens.Add(new(Kind.Name, s[from..i]));
            }
            else
            {
                if (c is '{' or '[' or '(') depth++;
                if (c is '}' or ']' or ')') depth--;
                if (c == '=' && i + 1 < s.Length && s[i + 1] == '=' || c is '!' or '<' or '>' && i + 1 < s.Length && s[i + 1] == '=')
                {
                    tokens.Add(new(Kind.Other, s.Substring(i, 2)));
                    i++;
                }
                else if (!char.IsWhiteSpace(c))
                {
                    tokens.Add(new(Kind.Other, c.ToString()));
                }
                i++;
            }
        }
        throw new FormatException();
    }

    static string Literal(string s, ref int i, char quote)
    {
        var text = new StringBuilder();
        for (i++; i < s.Length; i++)
        {
            if (s[i] == quote)
            {
                i++;
                return text.ToString();
            }
            if (s[i] != '\\' || i + 1 >= s.Length)
            {
                text.Append(s[i]);
                continue;
            }
            i++;
            var digits = s[i] switch { 'x' => 2, 'u' => 4, _ => 0 };
            if (digits > 0 && i + digits < s.Length && int.TryParse(s.AsSpan(i + 1, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
            {
                text.Append((char)code);
                i += digits;
                continue;
            }
            text.Append(s[i] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', var other => other });
        }
        throw new FormatException();
    }

    /// <summary>A short piece around <paramref name="at"/>, as it can be shown: nothing in it moves or hides the text beside it.</summary>
    static string Excerpt(string text, int at)
    {
        const int Before = 60, Length = 320;
        var from = Math.Max(0, at - Before);
        var to = Math.Min(text.Length, from + Length);
        var shown = new StringBuilder(from > 0 ? "…" : "");
        foreach (var c in text.AsSpan(from, to - from))
        {
            if (c is '\n' or '\r' or '\t') shown.Append(' ');
            else if (char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format) shown.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            else shown.Append(c);
        }
        return shown.Append(to < text.Length ? "…" : "").ToString();
    }
}
