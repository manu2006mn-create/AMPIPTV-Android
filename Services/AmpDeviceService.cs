using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Maui.Devices;
using Microsoft.Maui.Storage;

namespace AMPIPTV.Services;

public sealed record AmpDeviceIdentity(
    string DeviceId,
    string DeviceSecret,
    string DeviceName,
    string Platform,
    string MacAddress);

public sealed class AmpDeviceSyncResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public string DeviceId { get; init; } = "";
    public string MacAddress { get; init; } = "";
    public string? PlaylistPath { get; init; }
    public string DeviceStatus { get; init; } = "unknown";
}

/// <summary>
/// Identitatea AMPIPTV este unica pentru fiecare instalare si ramane stabila.
/// Cheia secreta nu este salvata in Preferences.
/// </summary>
public static class AmpDeviceService
{
    private const string ApiBaseUrl = "https://manu-iptv.manu2006mn-6e2.workers.dev";
    private const string DeviceIdKey = "AMPIPTV_DEVICE_ID";
    private const string DeviceSecretKey = "AMPIPTV_DEVICE_SECRET";
    private const string LastPlaylistPathKey = "AMPIPTV_SERVER_PLAYLIST_PATH";

    /// <summary>Baza serverului AMP-TV, refolosita si de asocierea TV prin cod
    /// (rutele /api/pairings vor fi adaugate in acelasi Worker).</summary>
    internal static string ServerBaseUrl => ApiBaseUrl;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    public static async Task<AmpDeviceIdentity> GetIdentityAsync()
    {
        string deviceId = Preferences.Get(DeviceIdKey, "");
        bool hadStoredDeviceId = Guid.TryParse(deviceId, out _);

        if (!hadStoredDeviceId)
        {
            deviceId = Guid.NewGuid().ToString("D").ToLowerInvariant();
            Preferences.Set(DeviceIdKey, deviceId);
        }

        string deviceSecret;
        try
        {
            deviceSecret = await SecureStorage.Default.GetAsync(DeviceSecretKey) ?? "";

            if (string.IsNullOrWhiteSpace(deviceSecret))
            {
                // DacÄƒ cheia securizatÄƒ a fost pierdutÄƒ, Ã®nregistrÄƒm un Device ID nou.
                // Altfel, un ID vechi asociat unei alte chei ar fi respins corect de server.
                if (hadStoredDeviceId)
                {
                    deviceId = Guid.NewGuid().ToString("D").ToLowerInvariant();
                    Preferences.Set(DeviceIdKey, deviceId);
                }

                deviceSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                await SecureStorage.Default.SetAsync(DeviceSecretKey, deviceSecret);
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Nu pot salva Ã®n siguranÈ›Äƒ cheia acestui dispozitiv. VerificÄƒ instalarea aplicaÈ›iei È™i Ã®ncearcÄƒ din nou.",
                ex);
        }

        string deviceName = DeviceInfo.Current.Name;
        if (string.IsNullOrWhiteSpace(deviceName))
            deviceName = "AMPIPTV";
        if (deviceName.Length > 60)
            deviceName = deviceName[..60];

        string platform = DeviceInfo.Current.Platform.ToString().ToLowerInvariant();
        if (platform.Length < 2 || platform.Length > 20 ||
            platform.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')))
        {
            platform = "unknown";
        }

        return new AmpDeviceIdentity(
            deviceId,
            deviceSecret,
            deviceName,
            platform,
            GetMacAddress());
    }

        private const string OwnerEmailKey = "AMPIPTV_OWNER_EMAIL";
public static void SaveOwnerEmail(string email)
    {
        Preferences.Set(OwnerEmailKey, (email ?? "").Trim().ToLowerInvariant());
    }

    public static string GetOwnerEmail()
    {
        return Preferences.Get(OwnerEmailKey, "");
    }

    public static async Task<AmpDeviceSyncResult> ConnectAndSyncAsync(string? ownerEmail = null)
    {
        AmpDeviceIdentity identity;

        try
        {
            identity = await GetIdentityAsync();
        }
        catch (Exception ex)
        {
            return new AmpDeviceSyncResult
            {
                Success = false,
                Message = ex.Message
            };
        }

        try
        {
            // ÃŽnregistrarea este idempotentÄƒ: acelaÈ™i Device ID È™i aceeaÈ™i cheie
            // pot fi trimise la fiecare pornire fÄƒrÄƒ sÄƒ creeze duplicate.
            string normalizedEmail = (ownerEmail ?? GetOwnerEmail()).Trim().ToLowerInvariant();

            var registration = new
            {
                deviceId = identity.DeviceId,
                deviceSecret = identity.DeviceSecret,
                deviceName = identity.DeviceName,
                platform = identity.Platform,
                mac = identity.MacAddress,
                ownerEmail = normalizedEmail
            };

            using HttpResponseMessage registerResponse = await Http.PostAsJsonAsync(
                $"{ApiBaseUrl}/api/device/register",
                registration);

            string registerBody = await registerResponse.Content.ReadAsStringAsync();
            if (!registerResponse.IsSuccessStatusCode)
            {
                return Failure(
                    ApiError(registerBody, $"ÃŽnregistrarea a eÈ™uat (HTTP {(int)registerResponse.StatusCode})."),
                    identity,
                    "registration_error");
            }

            using HttpRequestMessage statusRequest = CreateDeviceRequest(
                HttpMethod.Get,
                $"{ApiBaseUrl}/api/device/status?deviceId={Uri.EscapeDataString(identity.DeviceId)}",
                identity.DeviceSecret);

            using HttpResponseMessage statusResponse = await Http.SendAsync(statusRequest);
            string statusBody = await statusResponse.Content.ReadAsStringAsync();

            if (!statusResponse.IsSuccessStatusCode)
            {
                return Failure(
                    ApiError(statusBody, $"Nu pot verifica aprobarea (HTTP {(int)statusResponse.StatusCode})."),
                    identity,
                    "status_error");
            }

            using JsonDocument statusDocument = JsonDocument.Parse(statusBody);
            JsonElement statusRoot = statusDocument.RootElement;
            string serverStatus = ReadString(statusRoot, "status", "unknown");

            if (serverStatus == "pending")
            {
                return Failure(
                    "Dispozitiv Ã®nregistrat. AÈ™teaptÄƒ aprobarea administratorului Ã®n ADMIN â†’ Dispozitive AMPIPTV.",
                    identity,
                    "pending");
            }

            if (serverStatus != "active")
            {
                return Failure(
                    ReadString(statusRoot, "message", "Dispozitivul nu este activ."),
                    identity,
                    serverStatus);
            }

            bool accessActive = ReadBoolean(statusRoot, "accessActive", true);
            if (!accessActive)
            {
                return Failure(
                    "Dispozitiv asociat, dar abonamentul clientului este inactiv sau expirat.",
                    identity,
                    "subscription_inactive");
            }

            bool hasPlaylist = ReadBoolean(statusRoot, "hasPlaylist", false);
            if (!hasPlaylist)
            {
                return Failure(
                    "Dispozitiv aprobat. Administratorul trebuie sÄƒ Ã®ncarce playlistul clientului Ã®n ADMIN.",
                    identity,
                    "waiting_playlist");
            }

            using HttpRequestMessage playlistRequest = CreateDeviceRequest(
                HttpMethod.Get,
                $"{ApiBaseUrl}/api/device/playlist?deviceId={Uri.EscapeDataString(identity.DeviceId)}",
                identity.DeviceSecret);

            using HttpResponseMessage playlistResponse = await Http.SendAsync(playlistRequest);
            string playlistBody = await playlistResponse.Content.ReadAsStringAsync();

            if (playlistResponse.StatusCode == HttpStatusCode.Accepted)
            {
                return Failure(
                    ApiError(playlistBody, "Playlistul nu este Ã®ncÄƒ disponibil."),
                    identity,
                    "waiting_playlist");
            }

            if (!playlistResponse.IsSuccessStatusCode)
            {
                return Failure(
                    ApiError(playlistBody, $"DescÄƒrcarea playlistului a eÈ™uat (HTTP {(int)playlistResponse.StatusCode})."),
                    identity,
                    "playlist_error");
            }

            string? playlistPath = await SavePlaylistContentAsync(playlistBody);
            if (playlistPath == null)
            {
                return Failure(
                    "Serverul a raspuns, dar continutul primit nu este un playlist M3U valid.",
                    identity,
                    "invalid_playlist");
            }

            return new AmpDeviceSyncResult
            {
                Success = true,
                Message = "Conectat È™i aprobat. Playlistul AMP-TV a fost sincronizat.",
                DeviceId = identity.DeviceId,
                MacAddress = identity.MacAddress,
                PlaylistPath = playlistPath,
                DeviceStatus = "active"
            };
        }
        catch (TaskCanceledException)
        {
            return Failure("Conexiunea cu serverul AMP-TV a expirat. VerificÄƒ internetul È™i Ã®ncearcÄƒ din nou.", identity, "network_timeout");
        }
        catch (HttpRequestException ex)
        {
            return Failure("Nu mÄƒ pot conecta la serverul AMP-TV: " + ex.Message, identity, "network_error");
        }
        catch (JsonException)
        {
            return Failure("Serverul AMP-TV a trimis un rÄƒspuns pe care aplicaÈ›ia nu Ã®l poate interpreta.", identity, "invalid_response");
        }
        catch (Exception ex)
        {
            return Failure("Eroare la conectarea AMP-TV: " + ex.Message, identity, "error");
        }
    }


    /// <summary>
    /// Valideaza si salveaza un playlist M3U in spatiul privat al aplicatiei,
    /// in acelasi fisier folosit de sincronizarea cu serverul. Returneaza
    /// calea, sau null daca continutul nu este un M3U valid. Folosit si de
    /// asocierea TV prin cod (playlist primit de pe telefon).
    /// </summary>
    public static async Task<string?> SavePlaylistContentAsync(string playlistContent)
    {
        string normalized = playlistContent.TrimStart('\uFEFF', '\u0000', ' ', '\t', '\r', '\n');
        if (!normalized.StartsWith("#EXTM3U", StringComparison.Ordinal))
            return null;

        string playlistPath = Path.Combine(FileSystem.AppDataDirectory, "AMP-TV.m3u");
        Directory.CreateDirectory(FileSystem.AppDataDirectory);
        await File.WriteAllTextAsync(
            playlistPath,
            playlistContent,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        Preferences.Set(LastPlaylistPathKey, playlistPath);
        return playlistPath;
    }

    public static string GetLastPlaylistPath()
    {
        return Preferences.Get(LastPlaylistPathKey, "");
    }

    private static HttpRequestMessage CreateDeviceRequest(HttpMethod method, string url, string secret)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("X-Device-Secret", secret);
        return request;
    }

    private static AmpDeviceSyncResult Failure(
        string message,
        AmpDeviceIdentity identity,
        string status)
    {
        return new AmpDeviceSyncResult
        {
            Success = false,
            Message = message,
            DeviceId = identity.DeviceId,
            MacAddress = identity.MacAddress,
            DeviceStatus = status
        };
    }

    private static string ApiError(string json, string fallback)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            return ReadString(root, "error", ReadString(root, "message", fallback));
        }
        catch
        {
            return string.IsNullOrWhiteSpace(json) ? fallback : json;
        }
    }

    private static string ReadString(JsonElement root, string property, string fallback)
    {
        return root.ValueKind == JsonValueKind.Object &&
               root.TryGetProperty(property, out JsonElement value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;
    }

    private static bool ReadBoolean(JsonElement root, string property, bool fallback)
    {
        return root.ValueKind == JsonValueKind.Object &&
               root.TryGetProperty(property, out JsonElement value) &&
               value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;
    }

    private static string GetMacAddress()
    {
#if WINDOWS
        try
        {
            foreach (NetworkInterface network in NetworkInterface.GetAllNetworkInterfaces()
                         .Where(n => n.OperationalStatus == OperationalStatus.Up)
                         .Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211))
            {
                byte[] bytes = network.GetPhysicalAddress().GetAddressBytes();
                if (bytes.Length == 6 && bytes.Any(b => b != 0))
                {
                    return string.Join(":", bytes.Select(b => b.ToString("X2")));
                }
            }
        }
        catch
        {
            // Windows sau driverul de reÈ›ea poate sÄƒ nu expunÄƒ adresa MAC.
        }
#endif
        // Pe Android/iOS sistemul poate ascunde adresa MAC din motive de confidenÈ›ialitate.
        // Device ID + cheia secretÄƒ sunt identitatea realÄƒ È™i nu depind de MAC.
        return "";
    }
}



