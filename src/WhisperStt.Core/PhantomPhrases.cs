namespace WhisperStt.Core;

// Whisper's "phantom phrases": what it writes for breathing, noise or quiet, learned from the sign-offs of the subtitled
// videos it was trained on. On non-speech audio, "thank you" alone is a quarter of everything it invents and
// "thanks for watching" another tenth (Barański et al., 2025). A segment is dropped only when it is nothing but one of
// these AND Whisper wasn't sure of it, so a clearly said "Thank you!" still goes through.
public static class PhantomPhrases
{
    // Short sentences score lower than long ones: a clearly said "Thank you." or "Thanks." scores only 0.59-0.74 (medium
    // and turbo, several voices and speeds), while phantoms that get past the voice detector score about 0.3 and are
    // already dropped by the general 0.5 floor. This catches the few just above that floor without touching real ones.
    public const float MinProbability = 0.55f;

    // Compared by TextKey.Plain (lowercase letters and digits only), so case, spaces and punctuation don't matter:
    // "Thank you." and "thank you!" are the same. Accented letters are kept, so both spellings are listed where needed.
    private static readonly HashSet<string> Phrases = new(new[]
    {
        // English
        "thank you", "thank you so much", "thank you very much", "thanks", "thanks a lot", "thanks for watching",
        "thank you for watching", "thanks for watching and see you next time", "thank you for watching and see you next time",
        "thanks for listening", "thank you for listening", "please subscribe", "subscribe", "like and subscribe",
        "please like and subscribe", "see you next time", "see you in the next video", "bye", "bye bye", "goodbye",
        "you", "so", "the", "oh", "um", "uh", "hmm",
        // French
        "merci", "merci beaucoup", "merci davoir regardé", "merci davoir regarde", "merci de votre attention",
        "merci à tous", "au revoir", "abonnezvous", "à bientôt", "à la prochaine",
        // Spanish
        "gracias", "muchas gracias", "gracias por ver", "gracias por ver el video", "gracias por su atención",
        "suscríbete", "adiós", "hasta la próxima",
        // Portuguese
        "obrigado", "obrigada", "muito obrigado", "muito obrigada", "obrigado por assistir", "obrigada por assistir",
        "inscrevase", "tchau", "até a próxima",
        // Italian
        "grazie", "grazie mille", "grazie per la visione", "grazie a tutti", "ciao", "alla prossima", "iscriviti",
        // German
        "danke", "danke schön", "danke sehr", "vielen dank", "danke fürs zuschauen", "vielen dank fürs zuschauen",
        "tschüss", "bis zum nächsten mal",
        // Dutch
        "dank je", "dank je wel", "dank u", "dank u wel", "bedankt", "bedankt voor het kijken", "tot de volgende keer",
    }.Select(TextKey.Plain), StringComparer.Ordinal);

    // True when the whole text is one phantom phrase (said once or a few times: "Thank you. Thank you.").
    public static bool IsPhantom(string text)
    {
        var key = TextKey.Plain(text);
        if (key.Length == 0)
            return false;
        if (Phrases.Contains(key))
            return true;
        // The same phrase over and over, e.g. "Thank you. Thank you. Thank you."
        foreach (var phrase in Phrases)
            if (key.Length % phrase.Length == 0 && key.Length > phrase.Length && string.Concat(Enumerable.Repeat(phrase, key.Length / phrase.Length)) == key)
                return true;
        return false;
    }

    // Whether a segment Whisper wrote should be dropped as a phantom.
    public static bool ShouldDrop(string text, float probability) => probability < MinProbability && IsPhantom(text);
}
