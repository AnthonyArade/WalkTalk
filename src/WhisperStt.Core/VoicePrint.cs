using SherpaOnnx;

namespace WhisperStt.Core;

// A stretch of a clip, in samples.
public readonly record struct VoiceRange(int From, int To)
{
    public int Length => To - From;
}

// What a check of one clip found. Score: how much the best part of it sounds like the user (about 0.5-0.9 for the
// user, below 0.25 for anyone else). Heard: how much voice the clip held. Kept: how much of it was the user's.
public sealed record VoiceMatch(double Score, TimeSpan Heard, TimeSpan Kept)
{
    public bool IsUser => Kept > TimeSpan.Zero;
}

// Tells the user's voice from everyone else's (a game, a video, a song, a friend in the room), whatever they say and
// however loud they are. A speaker recognition model turns a stretch of speech into a direction in space; the same
// person's speech always points about the same way. The user's direction is the average of the sentences they recorded
// for voice training. Calls must run one at a time.
public sealed class VoicePrint : IDisposable
{
    // Measured on a user's own recordings against 30 other voices: the user scored 0.50 or more on 1.2 s of speech and
    // others 0.23 at most. On half a second, 96% of the user's clips still pass.
    public const double MinScore = 0.25;
    // A long clip is checked many times over, which gives a stranger more chances to pass once: a little stricter.
    private const double MinWindowScore = 0.30;
    public const int MinRecordings = 5;
    private const int MaxRecordings = 20;

    private const int Rate = 16000;
    // A clip runs on while anything makes sound, so a long one can hold the user and a video one after the other. It is
    // checked in windows, and only the parts that are the user's are kept.
    private const int SingleCheck = Rate * 2;       // up to this much voice is judged as a whole
    private const int Window = Rate * 3 / 2;
    private const int Step = Rate / 2;

    private readonly SpeakerEmbeddingExtractor _extractor;
    private readonly float[] _user;

    private VoicePrint(SpeakerEmbeddingExtractor extractor, float[] user)
    {
        _extractor = extractor;
        _user = user;
    }

    // recordings: WAV files of the user speaking; the last 20 are used, which is plenty.
    public static Task<VoicePrint> CreateAsync(string modelPath, IReadOnlyList<string> recordings) => Task.Run(() =>
    {
        var extractor = new SpeakerEmbeddingExtractor(new SpeakerEmbeddingExtractorConfig
        {
            Model = modelPath,
            NumThreads = Math.Clamp(Environment.ProcessorCount / 4, 1, 4),
            Provider = "cpu"
        });
        try
        {
            var voices = recordings.Reverse()
                .Select(file => AudioFiles.ReadSamples(File.ReadAllBytes(file)))
                .Where(samples => samples.Length >= Rate)
                .Take(MaxRecordings)
                .Select(samples => Direction(extractor, samples))
                .ToList();
            if (voices.Count < MinRecordings)
                throw new InvalidOperationException($"At least {MinRecordings} recordings of your voice are needed.");
            var average = new float[voices[0].Length];
            foreach (var voice in voices)
                for (var i = 0; i < average.Length; i++)
                    average[i] += voice[i];
            return new VoicePrint(extractor, Normalize(average));
        }
        catch
        {
            extractor.Dispose();
            throw;
        }
    });

    // How much a stretch of speech sounds like the user: 1 = the same, around 0 = someone else.
    public double Score(float[] speech)
    {
        var direction = Direction(_extractor, speech);
        double sum = 0;
        for (var i = 0; i < direction.Length; i++)
            sum += direction[i] * _user[i];
        return sum;
    }

    // Finds the user in a clip. voice: where the voice detector heard someone, in order. Returns the same kind of
    // ranges for the user's parts only; parts that belong together (no one else in between) share one inner list.
    public List<List<VoiceRange>> Find(float[] samples, IReadOnlyList<VoiceRange> voice, out VoiceMatch match)
    {
        // Only the voice itself, with the pauses taken out.
        var speech = new float[voice.Sum(v => v.Length)];
        var at = 0;
        foreach (var v in voice)
        {
            Array.Copy(samples, v.From, speech, at, v.Length);
            at += v.Length;
        }
        var heard = TimeSpan.FromSeconds((double)speech.Length / Rate);

        var best = 0.0;
        var mine = new List<VoiceRange>();   // in speech
        if (speech.Length <= SingleCheck)
        {
            best = speech.Length > 0 ? Score(speech) : 0;
            if (best >= MinScore)
                mine.Add(new VoiceRange(0, speech.Length));
        }
        else
        {
            best = -1;
            for (var from = 0; ; from += Step)
            {
                var last = from + Window >= speech.Length;
                if (last)
                    from = speech.Length - Window;
                var score = Score(speech[from..(from + Window)]);
                best = Math.Max(best, score);
                if (score >= MinWindowScore)
                {
                    // A window that is only partly the user's still matches, so its outer third isn't trusted,
                    // except at the very ends of the clip.
                    var range = new VoiceRange(from == 0 ? 0 : from + Step, last ? speech.Length : from + Window - Step);
                    if (mine.Count > 0 && range.From <= mine[^1].To + Step)
                        mine[^1] = mine[^1] with { To = range.To };
                    else
                        mine.Add(range);
                }
                if (last)
                    break;
            }
        }

        match = new VoiceMatch(best, heard, TimeSpan.FromSeconds((double)mine.Sum(m => m.Length) / Rate));
        return mine.Select(m => InClip(m, voice)).ToList();
    }

    // Where a range of the voice alone (pauses taken out) lies in the clip itself.
    private static List<VoiceRange> InClip(VoiceRange range, IReadOnlyList<VoiceRange> voice)
    {
        var found = new List<VoiceRange>();
        var at = 0;
        foreach (var v in voice)
        {
            var from = Math.Max(range.From, at);
            var to = Math.Min(range.To, at + v.Length);
            if (from < to)
                found.Add(new VoiceRange(v.From + from - at, v.From + to - at));
            at += v.Length;
        }
        return found;
    }

    private static float[] Direction(SpeakerEmbeddingExtractor extractor, float[] samples)
    {
        using var stream = extractor.CreateStream();
        stream.AcceptWaveform(Rate, samples);
        stream.InputFinished();
        return Normalize(extractor.Compute(stream));
    }

    private static float[] Normalize(float[] vector)
    {
        var length = Math.Sqrt(vector.Sum(x => (double)x * x));
        return length > 0 ? vector.Select(x => (float)(x / length)).ToArray() : vector;
    }

    public void Dispose() => _extractor.Dispose();
}
