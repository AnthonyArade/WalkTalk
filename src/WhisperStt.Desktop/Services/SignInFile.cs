using System.IO;

namespace WhisperStt.Desktop.Services;

// Writes a saved sign-in so that a power cut or a crash can't lose it. Twitch's renewal keys work once: if the newest
// one doesn't reach the disk, WalkTalk starts next time with a key that was already used, and the user must connect
// again. So the new key goes to a file of its own first, is forced onto the disk, and only then replaces the old file.
// If the PC goes down in between, that file is still there and is read instead.
internal static class SignInFile
{
    private const int Attempts = 4;

    private static string NewPath(string path) => path + ".new";

    // The saved bytes, newest first: a leftover ".new" file is newer than the main one. read turns bytes into a sign-in
    // and returns null when they are unreadable (half written, or from another PC); the next candidate is tried then.
    public static T? Read<T>(string path, Func<byte[], T?> read) where T : class
    {
        foreach (var candidate in new[] { NewPath(path), path })
        {
            try
            {
                if (!File.Exists(candidate) || read(File.ReadAllBytes(candidate)) is not { } found)
                    continue;
                if (candidate != path)
                    TryMove(candidate, path);
                return found;
            }
            catch (IOException)
            {
            }
        }
        return null;
    }

    // Throws when the file still can't be written after a few tries (locked by another program, disk full...).
    public static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = NewPath(path);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < Attempts)
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }

    public static void Delete(string path)
    {
        File.Delete(NewPath(path));
        File.Delete(path);
    }

    private static void TryMove(string from, string to)
    {
        try
        {
            File.Move(from, to, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Read from the ".new" file again next time.
        }
    }
}
