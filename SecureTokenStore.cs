using System.IO;
using System.Security.Cryptography;
using System.Text;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Json;
using Google.Apis.Util.Store;

namespace NotesSyncApp;

/// <summary>
/// Google OAuth token store that encrypts every entry with Windows DPAPI
/// (CurrentUser scope) before writing it to disk. A stolen copy of the
/// token folder cannot be reused on another machine or by another user.
/// </summary>
public sealed class DpapiFileDataStore : IDataStore
{
    private const string FileExtension = ".dpapi";

    private readonly string _folder;

    public DpapiFileDataStore(string folder)
    {
        _folder = folder;
        Directory.CreateDirectory(_folder);
    }

    private string FilePathFor(string key)
    {
        // Hash the key so it is safe as a file name on every file system and
        // does not leak the token type / account name in the folder listing.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Path.Combine(_folder, Convert.ToHexString(hash) + FileExtension);
    }

    public Task StoreAsync<T>(string key, T value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var json = NewtonsoftJsonSerializer.Instance.Serialize(value);
        var plain = Encoding.UTF8.GetBytes(json);
        var encrypted = ProtectedData.Protect(plain, optionalEntropy: null, DataProtectionScope.CurrentUser);

        var path = FilePathFor(key);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, encrypted);
        File.Move(tmp, path, overwrite: true);

        return Task.CompletedTask;
    }

    public Task DeleteAsync<T>(string key)
    {
        var path = FilePathFor(key);
        if (File.Exists(path))
            File.Delete(path);
        return Task.CompletedTask;
    }

    public Task<T> GetAsync<T>(string key)
    {
        var path = FilePathFor(key);
        if (!File.Exists(path))
            return Task.FromResult(default(T)!);

        try
        {
            var encrypted = File.ReadAllBytes(path);
            var plain = ProtectedData.Unprotect(encrypted, optionalEntropy: null, DataProtectionScope.CurrentUser);
            var value = NewtonsoftJsonSerializer.Instance.Deserialize<T>(Encoding.UTF8.GetString(plain));
            return Task.FromResult(value!);
        }
        catch (Exception ex)
        {
            // A token encrypted by another Windows user or a corrupted file cannot be
            // decrypted. Treat it as missing; the user will be asked to sign in again.
            ActivityLog.Write($"Stored Google token could not be read ({ex.GetType().Name}); sign-in will be required.");
            return Task.FromResult(default(T)!);
        }
    }

    public Task ClearAsync()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_folder, "*" + FileExtension))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }

        return Task.CompletedTask;
    }
}

public static class TokenStoreMigration
{
    private const string TokenKey = "user";

    /// <summary>
    /// Versions before 1.3.0 used Google's FileDataStore, which writes the refresh
    /// token as plain text. If such a token exists, encrypt it with DPAPI and
    /// delete the plain-text copy.
    /// </summary>
    public static async Task MigrateLegacyTokenAsync()
    {
        try
        {
            var legacy = new FileDataStore(LocalStore.TokenFolder, true);
            var secure = new DpapiFileDataStore(LocalStore.TokenFolder);

            if (await secure.GetAsync<TokenResponse>(TokenKey) != null)
                return;

            var token = await legacy.GetAsync<TokenResponse>(TokenKey);
            if (token == null)
                return;

            await secure.StoreAsync(TokenKey, token);
            await legacy.DeleteAsync<TokenResponse>(TokenKey);
            ActivityLog.Write("Migrated Google sign-in token to DPAPI-encrypted storage");
        }
        catch (Exception ex)
        {
            ActivityLog.Write($"Token migration skipped: {ex.Message}");
        }
    }
}
