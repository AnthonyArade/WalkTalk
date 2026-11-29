namespace WhisperStt.Desktop.ViewModels;

// A streaming platform that can tell whether the user's own stream is live, for "I'm streaming": listening stops
// once the stream has ended (see MainViewModel.CheckStreamAsync).
public interface IStreamWatcher
{
    // The platform's name, for messages ("Your Kick stream ended…").
    string Platform { get; }

    // True when this platform's stream end should stop listening (the option is on, OBS is on, signed in).
    bool WatchesStream { get; }

    // What the last check found, shown in the platform's card while listening ("" when not checking).
    string StreamStatus { get; set; }

    // Whether the stream is live; Live is null when the platform couldn't be asked, and Problem says why.
    Task<(bool? Live, string Problem)> IsLiveAsync();
}
