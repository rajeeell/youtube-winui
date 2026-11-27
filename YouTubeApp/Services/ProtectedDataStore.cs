using System.Security.Cryptography;
using System.Text;
using Google.Apis.Json;
using Google.Apis.Util.Store;

namespace YouTubeApp.Services;

/// <summary>
/// Google token store that keeps the OAuth refresh token on disk encrypted with Windows DPAPI
/// (only your Windows account can decrypt it). This is what keeps you signed in between launches.
/// </summary>
public sealed class ProtectedDataStore(string folder) : IDataStore
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("YouTubeApp.TokenStore.v1");

    string PathFor<T>(string key)
    {
        var safe = string.Concat($"{typeof(T).Name}-{key}".Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_'));
        return Path.Combine(folder, safe + ".bin");
    }

    public bool HasAny => Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.bin").Any();

    public Task StoreAsync<T>(string key, T value)
    {
        Directory.CreateDirectory(folder);
        var json = NewtonsoftJsonSerializer.Instance.Serialize(value);
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(PathFor<T>(key), data);
        return Task.CompletedTask;
    }

    public Task DeleteAsync<T>(string key)
    {
        var p = PathFor<T>(key);
        if (File.Exists(p)) File.Delete(p);
        return Task.CompletedTask;
    }

    public Task<T> GetAsync<T>(string key)
    {
        var p = PathFor<T>(key);
        if (!File.Exists(p)) return Task.FromResult<T>(default!);
        try
        {
            var json = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(p), Entropy, DataProtectionScope.CurrentUser));
            return Task.FromResult(NewtonsoftJsonSerializer.Instance.Deserialize<T>(json));
        }
        catch
        {
            return Task.FromResult<T>(default!);
        }
    }

    public Task ClearAsync()
    {
        if (Directory.Exists(folder))
            foreach (var f in Directory.EnumerateFiles(folder, "*.bin")) File.Delete(f);
        return Task.CompletedTask;
    }
}
