using System.Text;

namespace WhisperStt.Core;

// Turns a sentence into uwu speak, for the Funny mode. A C# port of the rules of uwuify by Daniel Liu
// (https://github.com/Daniel-Liu-c0deb0t/uwu, MIT License, Copyright (c) 2021 Daniel Liu), in the same order:
//   1. words: small -> smol, cute -> kawaii~, fluff -> floof, love -> luv, stupid -> baka, what -> nani, meow -> nya~
//   2. "nya": an n at the start of a word gets a y after it (naruhodo -> nyaruhodo)
//   3. l and r become w, everything is lowercased, and the first letter of some words stutters (hi -> h-hi)
//   4. a face or action is added after , . or ! (UwU, >w<, rawr x3, (ꈍᴗꈍ)...)
// Like the original, the randomness comes from a generator seeded the same way each time, so a sentence always
// comes out the same. Unlike it: words are matched whole (so "glove" stays a glove), links are left alone, a face
// can also end the sentence, and there is no 16-byte block limit on stutters and faces.
public static class Uwuify
{
    private static readonly (string From, string To)[] Words =
    [
        ("small", "smol"), ("cute", "kawaii~"), ("fluff", "floof"), ("love", "luv"),
        ("stupid", "baka"), ("what", "nani"), ("meow", "nya~")
    ];

    // The original's 32 faces and actions (":3" is in it twice, so it comes up twice as often).
    private static readonly string[] Faces =
    [
        "rawr x3", "OwO", "UwU", "o.O", "-.-", ">w<", "(⑅˘꒳˘)", "(ꈍᴗꈍ)", "(˘ω˘)", "(U ᵕ U❁)", "σωσ", "òωó",
        "(///ˬ///✿)", "(U ﹏ U)", "( ͡o ω ͡o )", "ʘwʘ", ":3", ":3", "XD", "nyaa~~", "mya", ">_<", "😳", "🥺", "😳😳😳",
        "rawr", "^^", "^^;;", "(ˆ ﻌ ˆ)♡", "^•ﻌ•^", "/(^•ω•^)", "(✿oωo)"
    ];

    public static string Apply(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;
        var rng = new XorShift32();
        var output = new StringBuilder(text.Length * 2);
        var tokens = Tokenize(text);
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Length == 0)
                continue;
            if (char.IsWhiteSpace(token[0]))
            {
                output.Append(token);
                continue;
            }
            if (IsLink(token))
            {
                output.Append(token);
                continue;
            }
            output.Append(Word(token, rng));
            // A face after a lone , . or ! that ends a word (followed by a space or the end of the sentence).
            var last = token[^1];
            var lonePunctuation = last is ',' or '.' or '!' && (token.Length < 2 || !IsPunctuation(token[^2]));
            if (lonePunctuation && (i + 1 >= tokens.Count || char.IsWhiteSpace(tokens[i + 1][0])))
                output.Append(' ').Append(Faces[rng.Bits(5)]);
        }
        return output.ToString();
    }

    // One word (with any punctuation stuck to it): the word table, nya, w, lowercase and maybe a stutter.
    private static string Word(string token, XorShift32 rng)
    {
        // Split off leading and trailing punctuation so "Love," still matches "love".
        int start = 0, end = token.Length;
        while (start < end && !char.IsLetterOrDigit(token[start])) start++;
        while (end > start && !char.IsLetterOrDigit(token[end - 1])) end--;
        var lead = token[..start];
        var core = token[start..end];
        var tail = token[end..];

        foreach (var (from, to) in Words)
            if (core.Equals(from, StringComparison.OrdinalIgnoreCase))
            {
                core = to;
                break;
            }

        var word = new StringBuilder(core.Length + 4);
        for (var i = 0; i < core.Length; i++)
        {
            var c = core[i];
            word.Append(c is 'l' or 'L' or 'r' or 'R' ? 'w' : c < 128 ? char.ToLowerInvariant(c) : c);
            // nya: an n that starts the word gets a y after it
            if (i == 0 && c is 'n' or 'N' && core.Length > 1 && char.IsLetter(core[1]) && core[1] is not ('y' or 'Y'))
                word.Append('y');
        }
        // Stutter on about one word in four that starts with a plain letter: "you" -> "y-you". (The original stutters
        // half the time but at most once per 16 bytes, which comes to about the same.)
        if (word.Length > 1 && word[0] is >= 'a' and <= 'z' && rng.Bits(2) == 0)
            word.Insert(0, $"{word[0]}-");
        return lead + word + tail;
    }

    private static bool IsPunctuation(char c) => char.IsPunctuation(c) || char.IsSymbol(c);

    private static bool IsLink(string token) =>
        token.Contains("://", StringComparison.Ordinal) || token.StartsWith("www.", StringComparison.OrdinalIgnoreCase) || token.Contains('@');

    // Words and the spaces between them, kept as they were.
    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        bool? space = null;
        foreach (var c in text)
        {
            var isSpace = char.IsWhiteSpace(c);
            if (space is not null && isSpace != space)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
            current.Append(c);
            space = isSpace;
        }
        if (current.Length > 0)
            tokens.Add(current.ToString());
        return tokens;
    }

    // The original's generator: xorshift32 plus a counter, seeded with the bytes of "uwu!".
    private sealed class XorShift32
    {
        private uint _state = 0x21757775, _counter = 0x21757775;

        public uint Next()
        {
            _state ^= _state << 13;
            _state ^= _state >> 17;
            _state ^= _state << 5;
            unchecked { _counter += 1234567891; }
            return unchecked(_state + _counter);
        }

        public int Bits(int bits) => (int)(Next() & ((1u << bits) - 1));
    }
}
