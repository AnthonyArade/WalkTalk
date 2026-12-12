namespace WhisperStt.Core;

// How loud the user's own voice usually is on this microphone, learned from the sentences they say.
// Whisper's inventions ("Thank you.", "Come on.") mostly come from sounds much quieter than the user's voice that the
// voice detector still let through: a breath, a mouth noise, a game or a friend talking in the background. Measured on
// a voice-trained turbo model: the user's own speech, even a single syllable, is 0.3-1.6x their usual level, while the
// same voice at background volume is 0.08-0.23x. So a clip far quieter than usual is not the user talking.
public sealed class VoiceLevel
{
    // Below this share of the usual level a clip is ignored outright.
    public const double MinShare = 0.3;
    // A sentence that is nothing but a phantom phrase must be at least this loud to be kept.
    public const double MinPhantomShare = 0.4;
    // Only clear sentences teach the usual level: at least this much voice, said with confidence. Short enough that
    // "Good morning." counts.
    public static readonly TimeSpan MinLearnSpeech = TimeSpan.FromSeconds(0.6);
    public const float MinLearnProbability = 0.6f;
    private const int Remembered = 20;
    public const int Needed = 2;   // until then nothing is judged

    private readonly List<double> _recent = [];
    private readonly Lock _gate = new();

    // The user's usual loudness (the median of the recent clear sentences), or null while still learning.
    public double? Usual
    {
        get
        {
            lock (_gate)
            {
                if (_recent.Count < Needed)
                    return null;
                var sorted = _recent.Order().ToList();
                return sorted[sorted.Count / 2];
            }
        }
    }

    // How loud a clip is compared with the user's usual voice (1 = as usual), or null while still learning.
    public double? ShareOf(double loudness) => Usual is { } usual && usual > 0 ? loudness / usual : null;

    public void Learn(double loudness, TimeSpan speech, float probability)
    {
        if (loudness <= 0 || speech < MinLearnSpeech || probability < MinLearnProbability)
            return;
        lock (_gate)
        {
            _recent.Add(loudness);
            if (_recent.Count > Remembered)
                _recent.RemoveAt(0);
        }
    }

    // How many clear sentences it has learned from (at most 20).
    public int Count { get { lock (_gate) return _recent.Count; } }

    // The levels learned so far, to keep for the next time WalkTalk starts.
    public List<double> Snapshot() { lock (_gate) return [.. _recent]; }

    // Starts again from levels kept from an earlier session (on the same microphone).
    public void Restore(IEnumerable<double>? levels)
    {
        lock (_gate)
        {
            _recent.Clear();
            if (levels is not null)
                _recent.AddRange(levels.Where(l => l > 0 && double.IsFinite(l)).TakeLast(Remembered));
        }
    }

    public void Reset()
    {
        lock (_gate)
            _recent.Clear();
    }

    // Why a sentence heard at this loudness should be dropped, or null to keep it.
    public string? Reject(string text, double loudness)
    {
        if (ShareOf(loudness) is not { } share)
            return null;
        if (share < MinShare)
            return $"much quieter than your voice ({share:0.00}x)";
        if (share < MinPhantomShare && PhantomPhrases.IsPhantom(text))
            return $"a phantom phrase, quieter than your voice ({share:0.00}x)";
        return null;
    }
}
