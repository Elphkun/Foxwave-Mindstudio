using System.Security.Cryptography;
using System.Text;

namespace MindStudio.App;

/// <summary>
/// Keeps a stream's private listen key (e.g. DI.FM premium) in settings.json, encrypted with Windows' per-user
/// encryption (DPAPI): only this Windows account on this PC can read it back, so a copied settings file is useless.
/// The key never goes into a session file, the log, or the project folder.
/// </summary>
internal static class StreamKeyStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MindStudio listen key v1");

    public static string? Load(AppSettings prefs)
    {
        if (string.IsNullOrEmpty(prefs.ListenKeyProtected)) return null;
        try
        {
            var plain = ProtectedData.Unprotect(Convert.FromBase64String(prefs.ListenKeyProtected), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception) { return null; } // made by another account or PC, or damaged: as if none were saved
    }

    /// <summary>Saves (or with null / empty, forgets) the key, and writes the settings file straight away.</summary>
    public static void Save(AppSettings prefs, string? key)
    {
        prefs.ListenKeyProtected = string.IsNullOrWhiteSpace(key)
            ? null
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), Entropy, DataProtectionScope.CurrentUser));
        prefs.Save();
    }

    public static bool HasKey(AppSettings prefs) => !string.IsNullOrEmpty(prefs.ListenKeyProtected);
}
