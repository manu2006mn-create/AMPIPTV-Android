using SkiaSharp;
using Svg.Skia;
using System.Security.Cryptography;
using System.Text;

namespace AMPIPTV.Services;

public static class ChannelLogoService
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0 Safari/537.36");

        return client;
    }

    public static async Task<string?> GetLogoPathAsync(
        string? url,
        CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp &&
             uri.Scheme != Uri.UriSchemeHttps))
            return null;

        try
        {
            string folder = Path.Combine(
                FileSystem.CacheDirectory,
                "ChannelLogos");

            Directory.CreateDirectory(folder);

            string hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)));

            string destination = Path.Combine(folder, hash + ".png");

            if (File.Exists(destination) &&
                new FileInfo(destination).Length > 0)
                return destination;

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);

            if (uri.Host.Contains("wikia.nocookie.net",
                StringComparison.OrdinalIgnoreCase) ||
                uri.Host.Contains("wikia.com",
                StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.Referrer =
                    new Uri("https://logos.fandom.com/");
            }

            using var response = await Http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
                return null;

            if (response.Content.Headers.ContentLength is long length &&
                length > 5 * 1024 * 1024)
                return null;

            byte[] data = await response.Content.ReadAsByteArrayAsync(
                cancellationToken);

            if (data.Length == 0 || data.Length > 5 * 1024 * 1024)
                return null;

            bool isSvg =
                (response.Content.Headers.ContentType?.MediaType?
                    .Contains("svg", StringComparison.OrdinalIgnoreCase) ?? false)
                || LooksLikeSvg(data);

            string temporary = destination + ".tmp";

            try
            {
                if (isSvg)
                {
                    using var input = new MemoryStream(data);
                    using var svg = new SKSvg();

                    if (svg.Load(input) is null)
                        return null;

                    using var output = File.Create(temporary);

                    if (!svg.Save(
                        output,
                        SKColors.Empty,
                        SKEncodedImageFormat.Png,
                        100,
                        2f,
                        2f))
                        return null;
                }
                else
                {
                    using var bitmap = SKBitmap.Decode(data);

                    if (bitmap is null)
                        return null;

                    using var image = SKImage.FromBitmap(bitmap);
                    using var encoded = image.Encode(
                        SKEncodedImageFormat.Png, 100);

                    if (encoded is null)
                        return null;

                    using var output = File.Create(temporary);
                    encoded.SaveTo(output);
                }

                if (!File.Exists(temporary) ||
                    new FileInfo(temporary).Length == 0)
                    return null;

                File.Move(temporary, destination, true);

                return destination;
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static bool LooksLikeSvg(byte[] data)
    {
        int count = Math.Min(data.Length, 1024);
        string beginning = Encoding.UTF8.GetString(data, 0, count);

        return beginning.Contains("<svg",
            StringComparison.OrdinalIgnoreCase);
    }
}
