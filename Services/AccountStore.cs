using System.Text.Json;
using Microsoft.Maui.Storage;

namespace AMPIPTV.Services;

public class PlaylistAccount
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "";
    public string Type { get; set; } = "M3U";
    public string ServerUrl { get; set; } = "";
    public string Username { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public static class AccountStore
{
    private const string StorageKey = "AMPIPTV_ACCOUNTS";

    public static async Task<List<PlaylistAccount>> GetAccountsAsync()
    {
        try
        {
            string json = Preferences.Get(StorageKey, "[]");

            return JsonSerializer.Deserialize<List<PlaylistAccount>>(json)
                   ?? new List<PlaylistAccount>();
        }
        catch
        {
            return new List<PlaylistAccount>();
        }
    }

    public static async Task SaveAccountAsync(
        PlaylistAccount account,
        string password)
    {
        var accounts = await GetAccountsAsync();

        var existing = accounts.FirstOrDefault(x => x.Id == account.Id);

        if (existing == null)
            accounts.Add(account);
        else
        {
            account.CreatedAt = existing.CreatedAt;
            accounts.Remove(existing);
            accounts.Add(account);
        }

        string json = JsonSerializer.Serialize(accounts);

        Preferences.Set(StorageKey, json);

        await SecureStorage.SetAsync(
            "AMPIPTV_PASSWORD_" + account.Id,
            password ?? "");
    }

    public static async Task<string> GetPasswordAsync(string id)
    {
        try
        {
            return await SecureStorage.GetAsync(
                "AMPIPTV_PASSWORD_" + id) ?? "";
        }
        catch
        {
            return "";
        }
    }

    public static async Task DeleteAccountAsync(string id)
    {
        var accounts = await GetAccountsAsync();

        accounts.RemoveAll(x => x.Id == id);

        Preferences.Set(
            StorageKey,
            JsonSerializer.Serialize(accounts));

        SecureStorage.Remove("AMPIPTV_PASSWORD_" + id);
    }
}