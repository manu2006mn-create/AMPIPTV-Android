using System.Net;
using System.Text.Json;

namespace AMPIPTV.Services;

/// <summary>
/// Configurarea asocierii TV prin cod, într-un singur loc.
/// Refolosește baza serverului existent de activare: rutele /api/pairings
/// se adaugă în același Worker Cloudflare. Până la adăugarea rutelor,
/// serverul răspunde 404 și aplicația arată un mesaj clar, fără să afecteze
/// fluxul actual de activare/sincronizare.
/// </summary>
public static class TvPairingOptions
{
    public static string BaseUrl => AmpDeviceService.ServerBaseUrl;

    /// <summary>Pagina mobilă deschisă de QR, cu codul precompletat.</summary>
    public static string MobilePageUrl(string code) =>
        $"{BaseUrl}/adauga?cod={Uri.EscapeDataString(code)}";

    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan OverallTimeout = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    public static bool IsConfigured =>
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme == Uri.UriSchemeHttps;
}

public enum TvPairingStatus
{
    Waiting,
    Ready,
    Expired,
    NotConfigured,
    NetworkError,
    InvalidResponse,
    Cancelled
}

public sealed record TvPairingSession(string Code, DateTimeOffset ExpiresAt);

public sealed record TvPairingResult(
    TvPairingStatus Status,
    string? PlaylistUrl,
    string Message);

/// <summary>
/// Client pentru asocierea televizorului prin cod de 6 cifre.
/// Contract aliniat cu Worker-ul de referință
/// (amp-tv/cloudflare/worker/src/index.js):
///   POST /api/pairings                 -> 201 { code, expiresAt }
///   GET  /api/pairings/:code           -> { status: "waiting"|"ready", expiresAt }
///   GET  /api/pairings/:code/playlist  -> 202 { status:"waiting" }
///                                         200 { playlistUrl } (o singură dată)
///                                         404 cod expirat/necunoscut
/// URL-ul playlistului poate conține credențiale ale furnizorului:
/// nu îl loga și nu îl salva în Preferences; descarcă playlistul și
/// păstrează-l doar în spațiul privat al aplicației.
/// </summary>
public sealed class TvPairingClient
{
    private readonly HttpClient _http;

    public TvPairingClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
    }

    public async Task<(TvPairingSession? Session, TvPairingResult? Error)> CreatePairingAsync(
        CancellationToken cancellationToken = default)
    {
        if (!TvPairingOptions.IsConfigured)
        {
            return (null, new TvPairingResult(
                TvPairingStatus.NotConfigured,
                null,
                "Asocierea prin cod nu este încă configurată pe server."));
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TvPairingOptions.RequestTimeout);

            // Codul se leagă de dispozitivul deja aprobat: serverul trebuie
            // să verifice identitatea (ca la /api/device/*) înainte de a
            // crea codul, ca asocierea să nu ocolească activarea.
            AmpDeviceIdentity identity = await AmpDeviceService.GetIdentityAsync();
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{TvPairingOptions.BaseUrl}/api/pairings");
            request.Headers.TryAddWithoutValidation("X-Device-Id", identity.DeviceId);
            request.Headers.TryAddWithoutValidation("X-Device-Secret", identity.DeviceSecret);

            using HttpResponseMessage response = await _http.SendAsync(request, timeout.Token);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return (null, new TvPairingResult(
                    TvPairingStatus.NotConfigured,
                    null,
                    "Asocierea prin cod nu este încă activă pe server."));
            }

            if (!response.IsSuccessStatusCode)
            {
                return (null, new TvPairingResult(
                    TvPairingStatus.NetworkError,
                    null,
                    $"Serverul a refuzat crearea codului (HTTP {(int)response.StatusCode})."));
            }

            string body = await response.Content.ReadAsStringAsync(timeout.Token);
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;

            string code = root.TryGetProperty("code", out JsonElement codeElement) &&
                          codeElement.ValueKind == JsonValueKind.String
                ? codeElement.GetString() ?? ""
                : "";

            long expiresAtMs = root.TryGetProperty("expiresAt", out JsonElement expiresElement) &&
                               expiresElement.ValueKind == JsonValueKind.Number &&
                               expiresElement.TryGetInt64(out long value)
                ? value
                : 0;

            if (code.Length != 6 || !code.All(char.IsAsciiDigit) || expiresAtMs <= 0)
            {
                return (null, new TvPairingResult(
                    TvPairingStatus.InvalidResponse,
                    null,
                    "Serverul a trimis un cod de asociere invalid."));
            }

            return (new TvPairingSession(
                code,
                DateTimeOffset.FromUnixTimeMilliseconds(expiresAtMs)), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (null, new TvPairingResult(
                TvPairingStatus.Cancelled, null, "Asocierea a fost anulată."));
        }
        catch (OperationCanceledException)
        {
            return (null, new TvPairingResult(
                TvPairingStatus.NetworkError, null,
                "Serverul de asociere nu a răspuns la timp."));
        }
        catch (HttpRequestException)
        {
            return (null, new TvPairingResult(
                TvPairingStatus.NetworkError, null,
                "Nu mă pot conecta la serverul de asociere. Verifică internetul."));
        }
        catch (JsonException)
        {
            return (null, new TvPairingResult(
                TvPairingStatus.InvalidResponse, null,
                "Răspunsul serverului de asociere nu poate fi interpretat."));
        }
    }

    /// <summary>
    /// Așteaptă ca telefonul să trimită playlistul, prin polling.
    /// Se oprește la expirarea codului, la timeout-ul general sau la anulare.
    /// Erorile temporare de rețea sunt tolerate până la deadline.
    /// </summary>
    public async Task<TvPairingResult> WaitForPlaylistAsync(
        TvPairingSession session,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!TvPairingOptions.IsConfigured)
        {
            return new TvPairingResult(
                TvPairingStatus.NotConfigured,
                null,
                "Asocierea prin cod nu este încă configurată pe server.");
        }

        DateTimeOffset deadline = session.ExpiresAt;
        DateTimeOffset overallDeadline = DateTimeOffset.UtcNow + TvPairingOptions.OverallTimeout;
        if (overallDeadline < deadline)
            deadline = overallDeadline;

        string url = $"{TvPairingOptions.BaseUrl}/api/pairings/{Uri.EscapeDataString(session.Code)}/playlist";
        AmpDeviceIdentity identity = await AmpDeviceService.GetIdentityAsync();
        string lastNetworkError = "Nu mă pot conecta la serverul de asociere.";

        while (DateTimeOffset.UtcNow < deadline)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new TvPairingResult(
                    TvPairingStatus.Cancelled, null, "Asocierea a fost anulată.");
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TvPairingOptions.RequestTimeout);

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("X-Device-Id", identity.DeviceId);
                request.Headers.TryAddWithoutValidation("X-Device-Secret", identity.DeviceSecret);
                using HttpResponseMessage response = await _http.SendAsync(request, timeout.Token);

                if (response.StatusCode == HttpStatusCode.Accepted)
                {
                    progress?.Report("Aștept playlistul de pe telefon…");
                }
                else if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return new TvPairingResult(
                        TvPairingStatus.Expired,
                        null,
                        "Codul a expirat. Generează un cod nou.");
                }
                else if (response.IsSuccessStatusCode)
                {
                    string body = await response.Content.ReadAsStringAsync(timeout.Token);
                    using JsonDocument document = JsonDocument.Parse(body);

                    string playlistUrl =
                        document.RootElement.TryGetProperty("playlistUrl", out JsonElement element) &&
                        element.ValueKind == JsonValueKind.String
                            ? element.GetString() ?? ""
                            : "";

                    if (!Uri.TryCreate(playlistUrl, UriKind.Absolute, out Uri? uri) ||
                        (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                    {
                        return new TvPairingResult(
                            TvPairingStatus.InvalidResponse,
                            null,
                            "Playlistul primit nu are o adresă validă.");
                    }

                    return new TvPairingResult(
                        TvPairingStatus.Ready,
                        uri.AbsoluteUri,
                        "Playlist primit de pe telefon.");
                }
                else
                {
                    lastNetworkError =
                        $"Serverul de asociere a răspuns cu HTTP {(int)response.StatusCode}.";
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new TvPairingResult(
                    TvPairingStatus.Cancelled, null, "Asocierea a fost anulată.");
            }
            catch (OperationCanceledException)
            {
                lastNetworkError = "Serverul de asociere nu a răspuns la timp.";
            }
            catch (HttpRequestException)
            {
                lastNetworkError = "Nu mă pot conecta la serverul de asociere. Verifică internetul.";
            }
            catch (JsonException)
            {
                return new TvPairingResult(
                    TvPairingStatus.InvalidResponse,
                    null,
                    "Răspunsul serverului de asociere nu poate fi interpretat.");
            }

            TimeSpan remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;

            try
            {
                await Task.Delay(
                    remaining < TvPairingOptions.PollInterval
                        ? remaining
                        : TvPairingOptions.PollInterval,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return new TvPairingResult(
                    TvPairingStatus.Cancelled, null, "Asocierea a fost anulată.");
            }
        }

        return new TvPairingResult(
            TvPairingStatus.Expired,
            null,
            $"Codul a expirat fără să primesc playlistul. {lastNetworkError}");
    }
}
