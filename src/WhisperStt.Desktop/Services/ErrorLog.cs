using System.IO;

namespace WhisperStt.Desktop.Services;

// A small log of what went wrong (listening that couldn't start, crashes), with the full details, so a user can
// send it when something fails on their PC. Kept in %LOCALAPPDATA%\WhisperStt\walktalk.log; once it passes 1 MB the
// older half is dropped. Holds no transcripts, only errors and the versions involved.
public static class ErrorLog
{
    // Settable so tests can keep their log apart from the user's.
    public static string FilePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WhisperStt", "walktalk.log");

    private const long MaxBytes = 1024 * 1024;
    private static readonly Lock Gate = new();

    // Records an error; returns the text written, for "Copy details".
    public static string Write(string what, Exception? ex = null) =>
        Append($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] WalkTalk {typeof(ErrorLog).Assembly.GetName().Version} · {Environment.OSVersion} · {what}" +
                    (ex is null ? "" : Environment.NewLine + ex) + Environment.NewLine + Environment.NewLine);

    // A one-line note of something WalkTalk decided on its own (e.g. a sentence it ignored), never what was said.
    public static void Note(string what) => Append($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {what}" + Environment.NewLine);

    private static string Append(string entry)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxBytes)
                {
                    var text = File.ReadAllText(FilePath);
                    File.WriteAllText(FilePath, text[(text.Length / 2)..]);
                }
                File.AppendAllText(FilePath, entry);
            }
        }
        catch (Exception logFailure) when (logFailure is IOException or UnauthorizedAccessException)
        {
            // The log is a help, never a reason to fail.
        }
        return entry.Trim();
    }
}
