using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WhisperStt.Core;

// Hides slurs and other words behind as many asterisks as they have letters. The words are in CensorList.txt.
public sealed partial class WordCensor
{
    private sealed record Entry(string Word, string[] SkippedIn, bool InAutoDetect);
    private sealed record Section(string Category, string Language, List<Entry> Words);

    private static readonly Lazy<(List<Section> Sections, List<string> Keep)> List = new(Load);

    // Each phrase to look for (its words separated by a space) and whether it is hidden or left alone.
    private readonly Dictionary<string, bool> _hide = [];
    private readonly int _longest;

    public WordCensor(IEnumerable<string> words)
    {
        foreach (var word in words)
        {
            var parts = Parts(word);
            Add(string.Join(' ', parts), true);
            Add(string.Concat(parts), true); // "porch monkey" written as one word
        }
        if (_hide.Count == 0)
            return;
        foreach (var phrase in List.Value.Keep)
            Add(string.Join(' ', Parts(phrase)), false);
        _longest = _hide.Keys.Max(k => k.Count(c => c == ' ') + 1);

        void Add(string key, bool hide)
        {
            _hide[key] = hide;
            if (!key.EndsWith('s'))
                _hide.TryAdd(key + "s", hide);
        }
    }

    // The words of a category for a language of the app ("en", "fr"... or "auto"): the English ones whatever the
    // language, since they are said in all of them, then the language's own (all of them in auto-detect).
    public static IReadOnlyList<string> WordsFor(string category, string language)
    {
        var auto = language == "auto";
        return List.Value.Sections
            .Where(s => s.Category == category && (s.Language == "en" || auto || s.Language == language))
            .SelectMany(s => s.Words)
            .Where(e => auto ? e.InAutoDetect : !e.SkippedIn.Contains(language))
            .Select(e => e.Word)
            .DistinctBy(KeyOf)
            .ToList();
    }

    // Every word of a category, in every language.
    public static IEnumerable<string> AllWords(string category) =>
        List.Value.Sections.Where(s => s.Category == category).SelectMany(s => s.Words).Select(e => e.Word);

    // What a word is compared by: its letters, without capitals, accents, spaces or hyphens.
    public static string KeyOf(string word) => string.Concat(Parts(word));

    // One asterisk per letter, so the length of the word shows: "porch monkey" -> "***** ******".
    public static string Mask(string word)
    {
        var masked = new StringBuilder(word.Length);
        foreach (var c in word.Normalize(NormalizationForm.FormC))
            if (char.IsLetterOrDigit(c))
                masked.Append('*');
            else if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                masked.Append(c);
        return masked.ToString();
    }

    // Whole words only, whatever their capitals and accents. The parts of a hyphenated word count as words, so
    // a slur is found inside "slur-like" and before "'s". The longest phrase wins, which is how an innocent one
    // ("Maine Coon") protects the word in it.
    public string Apply(string text)
    {
        if (_hide.Count == 0)
            return text;

        var tokens = Token().Matches(text);
        var keys = tokens.Select(t => HintCorrector.Key(t.Value)).ToArray();
        StringBuilder? result = null;
        int copied = 0, i = 0;
        while (i < tokens.Count)
        {
            var (length, hide) = Find(text, tokens, keys, i);
            if (hide)
            {
                var end = tokens[i + length - 1].Index + tokens[i + length - 1].Length;
                (result ??= new StringBuilder(text.Length)).Append(text, copied, tokens[i].Index - copied).Append(Mask(text[tokens[i].Index..end]));
                copied = end;
            }
            i += length;
        }
        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();
    }

    // The text as it should be read aloud: a voice would spell the asterisks out, or say nothing at all.
    // (A single asterisk is left alone: the Funny mode writes "*hic*".)
    public static string ForSpeech(string text) => Asterisks().Replace(text, "bleep");

    private (int Length, bool Hide) Find(string text, MatchCollection tokens, string[] keys, int start)
    {
        var count = 1;
        while (count < _longest && start + count < keys.Length && AreTogether(text, tokens[start + count - 1], tokens[start + count]))
            count++;
        for (; count > 0; count--)
            if (_hide.TryGetValue(string.Join(' ', keys, start, count), out var hide))
                return (count, hide);
        return (1, false);
    }

    // Words of one phrase have only spaces, hyphens or an apostrophe between them, no comma or full stop.
    private static bool AreTogether(string text, Match a, Match b)
    {
        for (var i = a.Index + a.Length; i < b.Index; i++)
            if (!char.IsWhiteSpace(text[i]) && text[i] is not ('-' or '‐' or '‑' or '\'' or '’'))
                return false;
        return true;
    }

    private static string[] Parts(string phrase) => Token().Matches(phrase).Select(m => HintCorrector.Key(m.Value)).ToArray();

    private static (List<Section>, List<string>) Load()
    {
        using var stream = typeof(WordCensor).Assembly.GetManifestResourceStream("WhisperStt.Core.CensorList.txt")
                           ?? throw new InvalidOperationException("CensorList.txt is missing from WhisperStt.Core.");
        using var reader = new StreamReader(stream);
        var sections = new List<Section>();
        var keep = new List<string>();
        var keeping = false;
        while (reader.ReadLine() is { } line)
        {
            line = line.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;
            if (line[0] == '[')
            {
                var name = line.Trim('[', ']').Split(' '); // "ethnicity en", or "keep"
                keeping = name.Length == 1;
                if (!keeping)
                    sections.Add(new Section(name[0], name[1], []));
                continue;
            }
            if (keeping)
            {
                keep.Add(line);
                continue;
            }
            var mark = line.IndexOfAny(['!', '~']);
            sections[^1].Words.Add(mark < 0
                ? new Entry(line, [], true)
                : new Entry(line[..mark].Trim(), line[(mark + 1)..].Split(' '), line[mark] == '~'));
        }
        return (sections, keep);
    }

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+")]
    private static partial Regex Token();

    [GeneratedRegex(@"\*{2,}")]
    private static partial Regex Asterisks();
}
