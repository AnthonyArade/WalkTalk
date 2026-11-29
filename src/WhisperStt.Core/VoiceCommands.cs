using System.Globalization;
using System.Text;

namespace WhisperStt.Core;

// Clear and Send act on the fields. The others control WalkTalk itself and are never sent anywhere: switching the
// Twitch or Kick chat on or off, and stopping listening.
public enum VoiceCommand { Clear, Send, TwitchOn, TwitchOff, KickOn, KickOff, StopListening }

// A sentence that is only a command is an instruction, not text to write:
// "Clean" empties the fields, "Send" / "Entry" / "Envoyé" presses Enter in them,
// "Twitch on" / "Turn off Kick" switches that chat, "Stop listening" stops the microphone.
// Case, accents and punctuation are ignored ("Send.", "envoye!"); a command inside a longer
// sentence is ordinary text, so pause briefly before and after saying one.
public static class VoiceCommands
{
    private static readonly Dictionary<string, VoiceCommand> Words = new()
    {
        ["clean"] = VoiceCommand.Clear,
        ["send"] = VoiceCommand.Send,
        ["entry"] = VoiceCommand.Send,
        ["enter"] = VoiceCommand.Send,     // how Whisper often writes "entry"
        ["envoye"] = VoiceCommand.Send,    // envoyé
        ["envoyer"] = VoiceCommand.Send,
        ["envoie"] = VoiceCommand.Send,
        ["envoyez"] = VoiceCommand.Send,   // how Whisper often writes "envoyé"

        // The Twitch and Kick chats, said in the ways people do ("Twitch on", "Turn on Twitch", "Turn Twitch chat off").
        ["twitchon"] = VoiceCommand.TwitchOn, ["turnontwitch"] = VoiceCommand.TwitchOn, ["turntwitchon"] = VoiceCommand.TwitchOn,
        ["twitchchaton"] = VoiceCommand.TwitchOn, ["turnontwitchchat"] = VoiceCommand.TwitchOn, ["turntwitchchaton"] = VoiceCommand.TwitchOn,
        ["twitchoff"] = VoiceCommand.TwitchOff, ["turnofftwitch"] = VoiceCommand.TwitchOff, ["turntwitchoff"] = VoiceCommand.TwitchOff,
        ["twitchchatoff"] = VoiceCommand.TwitchOff, ["turnofftwitchchat"] = VoiceCommand.TwitchOff, ["turntwitchchatoff"] = VoiceCommand.TwitchOff,
        ["kickon"] = VoiceCommand.KickOn, ["turnonkick"] = VoiceCommand.KickOn, ["turnkickon"] = VoiceCommand.KickOn,
        ["kickchaton"] = VoiceCommand.KickOn, ["turnonkickchat"] = VoiceCommand.KickOn, ["turnkickchaton"] = VoiceCommand.KickOn,
        ["kickoff"] = VoiceCommand.KickOff, ["turnoffkick"] = VoiceCommand.KickOff, ["turnkickoff"] = VoiceCommand.KickOff,
        ["kickchatoff"] = VoiceCommand.KickOff, ["turnoffkickchat"] = VoiceCommand.KickOff, ["turnkickchatoff"] = VoiceCommand.KickOff,
        // Stopping the microphone.
        ["stoplistening"] = VoiceCommand.StopListening, ["stoplisten"] = VoiceCommand.StopListening,
        ["turnofflistening"] = VoiceCommand.StopListening, ["stoplisteningnow"] = VoiceCommand.StopListening,
    };

    public static VoiceCommand? Match(string text)
    {
        var key = Normalize(text);
        return Words.TryGetValue(key, out var command) ? command : null;
    }

    // True for the commands that control WalkTalk rather than the fields.
    public static bool IsAppCommand(VoiceCommand command) => command is not (VoiceCommand.Clear or VoiceCommand.Send);

    // Lowercase letters only, accents removed: "Envoyé !" -> "envoye".
    private static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
            if (char.IsLetter(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                builder.Append(char.ToLowerInvariant(c));
        return builder.ToString();
    }
}
