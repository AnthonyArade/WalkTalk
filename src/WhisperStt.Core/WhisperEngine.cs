using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace WhisperStt.Core;

// Probability: Whisper's average confidence in the segment's words, 0..1.
public sealed record TranscriptSegment(TimeSpan Start, TimeSpan End, string Text, float Probability)
{
    // The audio the sentence was heard in, when the transcriber was asked to keep it.
    public SpokenClip? Clip { get; init; }
}

// What the model listened to for one stretch of speech (16 kHz mono WAV). Sentences said in one breath
// share the same clip. Kept so a transcript the user corrects can be learned from.
public sealed class SpokenClip(byte[] wav)
{
    public byte[] Wav { get; } = wav;
}

// The speech part of a clip, ready for Whisper. Offset: where it starts within the original clip.
public sealed class SpeechClip(MemoryStream wav, TimeSpan offset) : IDisposable
{
    public MemoryStream Wav { get; } = wav;
    public TimeSpan Offset { get; } = offset;
    public void Dispose() => Wav.Dispose();
}

// A loaded Whisper model plus a Silero voice detector. Calls must run one at a time.
public sealed partial class WhisperEngine : IAsyncDisposable
{
    // Real speech scores about 0.75-0.95; junk "heard" in noise (e.g. "K K", "Thank you.") about 0.3. 0.5 leaves a wide
    // margin above the junk while staying well below real speech.
    private const float MinProbability = 0.5f;
    private static readonly TimeSpan MinSpeech = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SpeechPadding = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MinClip = TimeSpan.FromSeconds(1.1); // whisper.cpp skips clips under 1 s

    // Credits from the subtitled videos Whisper was trained on, which it "hears" in quiet audio.
    private static readonly string[] SubtitleCredits =
        ["amara.org", "sous-titrage", "sous-titres réalisés", "sous-titres par", "subtitles by", "subtitled by", "transcribed by"];

    // Captions Whisper writes for sounds, here on their own without brackets (compared by TextKey.Plain).
    private static readonly HashSet<string> BareSoundCaptions =
        ["music", "musique", "música", "musica", "musik", "muziek", "applause", "applaudissements", "aplausos", "applausi",
         "laughter", "laughs", "rires", "risas", "risos", "risate", "lachen", "gelächter", "silence", "silencio", "noise"];

    private readonly WhisperFactory _factory;
    private readonly WhisperProcessor _processor;
    private readonly WhisperVadFactory _vadFactory;
    private readonly WhisperVadProcessor _vad;
    private readonly IReadOnlyList<string> _hints;

    private WhisperEngine(WhisperFactory factory, WhisperProcessor processor, WhisperVadFactory vadFactory, WhisperVadProcessor vad,
        string modelName, string language, string prompt)
    {
        _factory = factory;
        _processor = processor;
        _vadFactory = vadFactory;
        _vad = vad;
        ModelName = modelName;
        Language = language;
        Prompt = prompt;
        _hints = HintCorrector.ParseHints(prompt);
        Backend = $"{RuntimeOptions.LoadedLibrary}" switch
        {
            "Vulkan" => "GPU (Vulkan)",
            "Cuda" => "GPU (CUDA)",
            var other when other.StartsWith("Cpu", StringComparison.Ordinal) => "CPU",
            var other => other
        };
    }

    public string ModelName { get; }
    public string Language { get; }
    public string Prompt { get; }

    // Where the model runs, e.g. "GPU (Vulkan)" or "CPU". Whisper.net uses the GPU when it can and falls back to the CPU.
    public string Backend { get; }

    // prompt: comma-separated words Whisper should expect (names, jargon). They nudge Whisper while it
    // listens, and HintCorrector then restores their exact spelling in what it wrote.
    public static async Task<WhisperEngine> LoadAsync(string modelName, string language, string prompt = "",
        Action<string>? log = null, CancellationToken ct = default)
    {
        var path = await ModelCatalog.EnsureModelAsync(modelName, log, ct).ConfigureAwait(false);
        var vadPath = await ModelCatalog.EnsureVadModelAsync(ct).ConfigureAwait(false);
        log?.Invoke($"Loading the '{modelName}' model...");
        var engine = await Task.Run(() =>
        {
            NativeRuntime.EnsureLoaded();
            var factory = WhisperFactory.FromPath(path);
            // No temperature fallback: on silence or noise Whisper otherwise retries up to five times,
            // producing junk to its length limit each time, which can stall live dictation for 20+ seconds.
            // No context: each sentence is decoded on its own, so one invented phrase can't snowball into the next.
            var builder = factory.CreateBuilder()
                .WithLanguage(language)
                .WithTemperatureInc(0f)
                .WithNoContext()
                .WithProbabilities();
            var hints = HintCorrector.ParseHints(prompt);
            if (hints.Count > 0)
                builder = builder.WithPrompt(string.Join(", ", hints) + ".");

            var vadFactory = WhisperVadFactory.FromPath(vadPath);
            var vad = vadFactory.CreateBuilder().WithUseGpu(false).Build();
            return new WhisperEngine(factory, builder.Build(), vadFactory, vad, modelName, language, prompt.Trim());
        }, ct).ConfigureAwait(false);

        // The first transcription on a GPU compiles its shaders, which can take many seconds the very first time.
        // Do it now on silence so the first real sentence isn't delayed.
        log?.Invoke($"Warming up the '{modelName}' model on the {engine.Backend}...");
        using var silence = AudioFiles.CreateSilence(MinClip);
        await foreach (var _ in engine._processor.ProcessAsync(silence, ct).ConfigureAwait(false)) { }
        return engine;
    }

    // Keeps only the part of a clip where Silero hears a human voice, or returns null if there is none
    // (clicks, typing, coughs, fans). Whisper invents text such as "Thank you." when given non-speech.
    public SpeechClip? ExtractSpeech(byte[] wav)
    {
        var samples = AudioFiles.ReadSamples(wav);
        var voice = FindVoice(samples);
        return voice.Count == 0 ? null : Cut(samples, voice);
    }

    // The same, keeping only what the user said themselves. Empty when there was no voice, or only other people's;
    // match is null when there was no voice at all.
    public IReadOnlyList<SpeechClip> ExtractSpeechOf(VoicePrint user, byte[] wav, out VoiceMatch? match)
    {
        match = null;
        var samples = AudioFiles.ReadSamples(wav);
        var voice = FindVoice(samples);
        if (voice.Count == 0)
            return [];
        var mine = user.Find(samples, voice, out match);
        // Padding a part must not bring the neighbouring voice back in, so it stops at what belongs to someone else.
        return mine.Select(part => Cut(samples, part,
            voice.Where(v => v.From < part[0].From).Select(v => Math.Min(v.To, part[0].From)).DefaultIfEmpty(0).Max(),
            voice.Where(v => v.To > part[^1].To).Select(v => Math.Max(v.From, part[^1].To)).DefaultIfEmpty(samples.Length).Min())).ToList();
    }

    // Where Silero hears a human voice; nothing when it adds up to less than a quarter of a second.
    private List<VoiceRange> FindVoice(float[] samples)
    {
        var rate = AudioFiles.WhisperFormat.SampleRate;
        var voice = _vad.DetectSpeech(samples)
            .Select(s => new VoiceRange(Math.Max(0, (int)(s.Start.TotalSeconds * rate)), Math.Min(samples.Length, (int)(s.End.TotalSeconds * rate))))
            .Where(v => v.Length > 0)
            .ToList();
        return voice.Sum(v => v.Length) < MinSpeech.TotalSeconds * rate ? [] : voice;
    }

    private static SpeechClip Cut(float[] samples, List<VoiceRange> voice, int notBefore = 0, int notAfter = int.MaxValue)
    {
        var rate = AudioFiles.WhisperFormat.SampleRate;
        var padding = (int)(SpeechPadding.TotalSeconds * rate);
        var from = Math.Max(notBefore, voice[0].From - padding);
        var to = Math.Min(Math.Min(samples.Length, notAfter), voice[^1].To + padding);

        // Very short words are centred in silence: trailing silence alone invites invented endings.
        var length = to - from;
        var padded = new float[Math.Max(length, (int)(MinClip.TotalSeconds * rate))];
        var lead = (padded.Length - length) / 2;
        Array.Copy(samples, from, padded, lead, length);
        return new SpeechClip(AudioFiles.ToWav(padded), TimeSpan.FromSeconds((double)(from - lead) / rate));
    }

    public async IAsyncEnumerable<TranscriptSegment> TranscribeAsync(Stream wav, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var segment in _processor.ProcessAsync(wav, ct).ConfigureAwait(false))
        {
            var text = CleanText(segment.Text, _hints);
            if (text is not null && segment.Probability >= MinProbability && !PhantomPhrases.ShouldDrop(text, segment.Probability))
                yield return new TranscriptSegment(segment.Start, segment.End, HintCorrector.Apply(text, _hints), segment.Probability);
        }
    }

    // Removes sound captions ("*click*", "[Music]", "(rires)", "♪") and drops text that is only
    // a caption, punctuation, a subtitle credit or Whisper reciting the whole hint list back.
    // A single hint said on its own ("WalkTalk.") is real speech and is kept. Returns null when nothing is left.
    public static string? CleanText(string raw, IReadOnlyList<string>? hints = null)
    {
        var text = Whitespace().Replace(SoundCaptions().Replace(raw, " "), " ").Trim();
        if (!text.Any(char.IsLetterOrDigit))
            return null;
        // A sound caption written without its brackets: "Music.", "Applause!"
        if (BareSoundCaptions.Contains(TextKey.Plain(text)))
            return null;
        if (SubtitleCredits.Any(credit => text.Contains(credit, StringComparison.OrdinalIgnoreCase)))
            return null;
        if (hints is { Count: >= 2 } && TextKey.Plain(text) == TextKey.Plain(string.Concat(hints)))
            return null;
        // A runaway loop ("Zzzzzzzz...", "p-p-p-p-p...", "no, no, no..." 15 times or more) is never real speech.
        if (LetterLoop().IsMatch(text))
            return null;
        var collapsed = CollapseRepeats(text, out var longestRun);
        return longestRun >= RunawayRepeats ? null : collapsed;
    }

    // A loop this long is Whisper stuck, not speech: the whole sentence is dropped rather than cut back to 5.
    public const int RunawayRepeats = 15;

    // The same 1-4 characters (starting with a letter) 15 times or more in a row within one word. A real "Noooo" or
    // "hahaha" stays well under that.
    [GeneratedRegex(@"(\p{L}\S{0,3}?)\1{14,}", RegexOptions.IgnoreCase)]
    private static partial Regex LetterLoop();

    // Whisper sometimes loops: "I I I I I I I I" or one phrase over and over. A word or phrase of up to 8 words said
    // more than 5 times in a row is cut back to 5; real speech goes up to about 5 ("no, no, no, no, no").
    public const int MaxRepeats = 5;
    private const int MaxRepeatedWords = 8;

    public static string CollapseRepeats(string text) => CollapseRepeats(text, out _);

    // longestRun: the most times a word or phrase was said in a row.
    public static string CollapseRepeats(string text, out int longestRun)
    {
        longestRun = 1;
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var keys = words.Select(TextKey.Plain).ToList();
        for (var i = 0; i < words.Count; i++)
        {
            for (var n = 1; n <= MaxRepeatedWords && i + n * (MaxRepeats + 1) <= words.Count; n++)
            {
                if (keys.Skip(i).Take(n).Any(k => k.Length == 0))
                    continue;
                var times = 1;
                while (i + (times + 1) * n <= words.Count && Same(i, i + times * n, n))
                    times++;
                longestRun = Math.Max(longestRun, times);
                if (times <= MaxRepeats)
                    continue;
                var from = i + MaxRepeats * n;
                var count = (times - MaxRepeats) * n;
                // Keep the punctuation that ended the run ("No, no, ... no." keeps its full stop, not a comma).
                var kept = words[from - 1];
                words[from - 1] = kept[..^TrailingPunctuation(kept).Length] + TrailingPunctuation(words[from + count - 1]);
                words.RemoveRange(from, count);
                keys.RemoveRange(from, count);
                break;
            }
        }
        return string.Join(' ', words);

        bool Same(int a, int b, int n)
        {
            for (var k = 0; k < n; k++)
                if (keys[a + k] != keys[b + k])
                    return false;
            return true;
        }

        static string TrailingPunctuation(string word) =>
            new(word.Reverse().TakeWhile(c => !char.IsLetterOrDigit(c)).Reverse().ToArray());
    }

    [GeneratedRegex(@"\*[^*]*\*|\[[^\]]*\]|\([^)]*\)|[♪♫]+")]
    private static partial Regex SoundCaptions();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    public async ValueTask DisposeAsync()
    {
        await _processor.DisposeAsync().ConfigureAwait(false);
        _factory.Dispose();
        await _vad.DisposeAsync().ConfigureAwait(false);
        _vadFactory.Dispose();
    }
}
