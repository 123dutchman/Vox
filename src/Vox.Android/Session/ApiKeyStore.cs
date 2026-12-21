using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace Vox.Android.Session;

/// <summary>
/// The Gemini API key, encrypted with a key that never leaves the Android Keystore (AES-GCM). Only this app can read
/// it; it is not in backups (allowBackup is off) and never in a log.
/// </summary>
public static class ApiKeyStore
{
    private const string Alias = "vox-gemini-key";
    private const string FileName = "gemini.key";

    private static string PathIn(Context c) => System.IO.Path.Combine(c.FilesDir!.AbsolutePath, FileName);

    public static bool Has(Context c) => File.Exists(PathIn(c));

    public static void Save(Context c, string apiKey)
    {
        var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        cipher.Init(CipherMode.EncryptMode, Key());
        var iv = cipher.GetIV()!;
        var data = cipher.DoFinal(System.Text.Encoding.UTF8.GetBytes(apiKey.Trim()))!;
        File.WriteAllText(PathIn(c), Convert.ToBase64String(iv) + ":" + Convert.ToBase64String(data));
    }

    public static string? Load(Context c)
    {
        try
        {
            if (!Has(c)) return null;
            var parts = File.ReadAllText(PathIn(c)).Split(':');
            var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
            cipher.Init(CipherMode.DecryptMode, Key(), new GCMParameterSpec(128, Convert.FromBase64String(parts[0])));
            return System.Text.Encoding.UTF8.GetString(cipher.DoFinal(Convert.FromBase64String(parts[1]))!);
        }
        catch { return null; }
    }

    public static void Delete(Context c)
    {
        if (Has(c)) File.Delete(PathIn(c));
    }

    private static IKey Key()
    {
        var ks = KeyStore.GetInstance("AndroidKeyStore")!;
        ks.Load(null);
        if (!ks.ContainsAlias(Alias))
        {
            var gen = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore")!;
            gen.Init(new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
                .SetBlockModes(KeyProperties.BlockModeGcm)
                .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
                .Build());
            gen.GenerateKey();
        }
        return ks.GetKey(Alias, null)!;
    }
}
