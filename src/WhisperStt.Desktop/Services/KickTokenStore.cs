using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WhisperStt.Core;

namespace WhisperStt.Desktop.Services;

// Keeps the Kick sign-in between runs. The tokens let anyone holding them post chat messages as the
// user, so they are encrypted with Windows data protection: only this Windows account on this PC can
// read the file, and they are never written to the ordinary settings file.
public static class KickTokenStore
{
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("WalkTalk.Kick");

    // Settable so tests can keep their sign-in apart from the user's.
    public static string FilePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WhisperStt", "kick-sign-in.bin");

    public static KickSession? Load() => SignInFile.Read(FilePath, bytes =>
    {
        try
        {
            return JsonSerializer.Deserialize<KickSession>(ProtectedData.Unprotect(bytes, Purpose, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null; // unreadable (copied from another PC, damaged): the user simply connects again
        }
    });

    // Safe against a power cut (see SignInFile). Throws when the file can't be written.
    public static void Save(KickSession session) =>
        SignInFile.Write(FilePath, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(session), Purpose, DataProtectionScope.CurrentUser));

    public static void Clear() => SignInFile.Delete(FilePath);
}
