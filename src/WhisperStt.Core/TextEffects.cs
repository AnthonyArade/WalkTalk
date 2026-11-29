using System.Text;

namespace WhisperStt.Core;

// More playful rewrites of a sentence for the Funny mode, besides UwU (see Uwuify). Written for WalkTalk.
// Each keeps links and @mentions as they are, and is random in a repeatable way: the randomness is seeded by the
// sentence itself, so the same sentence always comes out the same.
public static class TextEffects
{
    // ---------- Pirate ----------

    // Whole words, matched without regard to case; the replacement takes the word's capital letter.
    private static readonly Dictionary<string, string> PirateWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hello"] = "ahoy", ["hi"] = "ahoy", ["hey"] = "ahoy", ["howdy"] = "ahoy",
        ["my"] = "me", ["myself"] = "meself", ["friend"] = "matey", ["friends"] = "mateys", ["buddy"] = "matey", ["pal"] = "matey",
        ["yes"] = "aye", ["yeah"] = "aye", ["yep"] = "aye", ["ok"] = "aye aye", ["okay"] = "aye aye", ["no"] = "nay", ["nope"] = "nay",
        ["you"] = "ye", ["your"] = "yer", ["you're"] = "ye be", ["yourself"] = "yerself",
        ["is"] = "be", ["are"] = "be", ["am"] = "be", ["isn't"] = "be not", ["aren't"] = "be not",
        ["the"] = "th'", ["of"] = "o'", ["for"] = "fer", ["and"] = "an'", ["to"] = "t'", ["with"] = "wit'",
        ["stop"] = "avast", ["wait"] = "avast", ["money"] = "doubloons", ["cash"] = "doubloons", ["coins"] = "doubloons", ["gold"] = "booty",
        ["beer"] = "grog", ["drink"] = "grog", ["drinks"] = "grog", ["water"] = "bilge water", ["food"] = "grub",
        ["man"] = "lad", ["boy"] = "lad", ["dude"] = "buccaneer", ["guy"] = "buccaneer", ["guys"] = "buccaneers",
        ["girl"] = "lass", ["woman"] = "lass", ["everyone"] = "me hearties", ["everybody"] = "me hearties", ["chat"] = "crew",
        ["stream"] = "voyage", ["streamer"] = "cap'n", ["captain"] = "cap'n", ["boss"] = "cap'n", ["house"] = "ship", ["car"] = "ship",
        ["wow"] = "shiver me timbers", ["omg"] = "blow me down", ["awesome"] = "grand", ["cool"] = "shipshape", ["nice"] = "fine",
        ["great"] = "mighty fine", ["stupid"] = "scurvy", ["idiot"] = "landlubber", ["noob"] = "landlubber", ["bad"] = "cursed",
        ["treasure"] = "booty", ["loot"] = "plunder", ["steal"] = "plunder", ["kill"] = "keelhaul", ["run"] = "flee",
        ["sea"] = "briny deep", ["ocean"] = "briny deep", ["bye"] = "fair winds", ["goodbye"] = "fair winds", ["thanks"] = "thank ye",
        ["think"] = "reckon", ["really"] = "mighty", ["very"] = "mighty", ["where"] = "whar", ["over"] = "o'er", ["before"] = "afore",
    };

    private static readonly string[] PirateEndings = [", arr!", ", arrr!", ". Yo ho ho!", ", matey!", ". Shiver me timbers!", ", ye scallywag!", ". Arr!"];

    // Pirate talk: word swaps, "-ing" as "-in'", and now and then a pirate cry at the end.
    public static string Pirate(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;
        var rng = new Random(Seed(text));
        var output = new StringBuilder(text.Length + 16);
        foreach (var token in Tokens(text))
        {
            if (char.IsWhiteSpace(token[0]) || IsLink(token))
            {
                output.Append(token);
                continue;
            }
            var (lead, word, tail) = Split(token);
            if (word.Length > 0 && PirateWords.TryGetValue(word, out var swap))
                word = MatchCase(word, swap);
            else if (word.Length > 4 && word.EndsWith("ing", StringComparison.OrdinalIgnoreCase))
                word = word[..^1] + "'"; // sailing -> sailin'
            output.Append(lead).Append(word).Append(tail);
        }
        // A pirate cry on about two sentences in three, in place of the full stop.
        if (rng.Next(3) > 0)
        {
            var end = output.ToString().TrimEnd();
            var punctuation = end.Length > 0 && end[^1] is '.' or '!' or '?' ? end[^1] : '\0';
            if (punctuation != '?')
            {
                var body = punctuation == '\0' ? end : end[..^1];
                return body + PirateEndings[rng.Next(PirateEndings.Length)];
            }
        }
        return output.ToString();
    }

    // ---------- Drunk ----------

    private static readonly string[] Hiccups = ["*hic*", "*hic!*", "*burp*", "...", "*hic*"];

    // Drunk talk: stretched vowels, slurred s, swapped letters, hiccups.
    public static string Drunk(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;
        var rng = new Random(Seed(text));
        var output = new StringBuilder(text.Length * 2);
        var words = 0;
        foreach (var token in Tokens(text))
        {
            if (char.IsWhiteSpace(token[0]) || IsLink(token))
            {
                output.Append(token);
                continue;
            }
            var (lead, word, tail) = Split(token);
            output.Append(lead).Append(Slur(word, rng)).Append(tail);
            // A hiccup after about one word in six (never the first).
            if (++words > 1 && rng.Next(6) == 0)
                output.Append(' ').Append(Hiccups[rng.Next(Hiccups.Length)]);
        }
        return output.ToString();
    }

    private static string Slur(string word, Random rng)
    {
        if (word.Length < 2 || !word.All(char.IsLetter))
            return word;
        var w = new StringBuilder(word);
        // s and soft c become sh, about half the time: "sure" -> "shure", "nice" -> "nishe"
        if (rng.Next(2) == 0)
            for (var i = 0; i < w.Length; i++)
                if (w[i] is 's' or 'S' && (i + 1 >= w.Length || w[i + 1] is not ('h' or 'H')))
                {
                    w.Insert(i + 1, char.IsUpper(w[i]) ? 'H' : 'h');
                    i++;
                }
        // a stretched vowel, about one word in three: "fine" -> "fiiine"
        if (rng.Next(3) == 0)
        {
            var vowels = Enumerable.Range(0, w.Length).Where(i => "aeiouAEIOU".Contains(w[i])).ToList();
            if (vowels.Count > 0)
            {
                var at = vowels[rng.Next(vowels.Count)];
                w.Insert(at, new string(char.ToLowerInvariant(w[at]), rng.Next(1, 4)));
            }
        }
        // two letters swapped, about one longer word in five: "really" -> "raelly"
        if (w.Length > 4 && rng.Next(5) == 0)
        {
            var at = rng.Next(1, w.Length - 2);
            (w[at], w[at + 1]) = (w[at + 1], w[at]);
        }
        return w.ToString();
    }

    // ---------- shared ----------

    // A seed from the sentence (not string.GetHashCode, which changes from run to run).
    private static int Seed(string text)
    {
        unchecked
        {
            var hash = 17;
            foreach (var c in text)
                hash = hash * 31 + c;
            return hash;
        }
    }

    private static string MatchCase(string original, string replacement) =>
        original.Length > 0 && char.IsUpper(original[0]) ? char.ToUpperInvariant(replacement[0]) + replacement[1..] : replacement;

    // A word with the punctuation stuck to it split off: "(Hello," -> "(", "Hello", ",". Apostrophes stay in the word.
    private static (string Lead, string Word, string Tail) Split(string token)
    {
        int start = 0, end = token.Length;
        while (start < end && !char.IsLetterOrDigit(token[start])) start++;
        while (end > start && !char.IsLetterOrDigit(token[end - 1])) end--;
        return (token[..start], token[start..end], token[end..]);
    }

    private static bool IsLink(string token) =>
        token.Contains("://", StringComparison.Ordinal) || token.StartsWith("www.", StringComparison.OrdinalIgnoreCase) || token.Contains('@');

    // Words and the spaces between them, kept as they were.
    private static IEnumerable<string> Tokens(string text)
    {
        var current = new StringBuilder();
        bool? space = null;
        foreach (var c in text)
        {
            var isSpace = char.IsWhiteSpace(c);
            if (space is not null && isSpace != space)
            {
                yield return current.ToString();
                current.Clear();
            }
            current.Append(c);
            space = isSpace;
        }
        if (current.Length > 0)
            yield return current.ToString();
    }
}
