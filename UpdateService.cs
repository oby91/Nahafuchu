using System.Net.Http.Headers;
using System.Net.Http;
using System.IO;
using System.Text.Json;

namespace Nahafuchu;

internal sealed record AvailableUpdate(Version Version, Uri InstallerUri);

internal static class UpdateService
{
    private static readonly HttpClient Client = CreateClient();
    private const string Repository = "oby91/Nahafuchu";

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Nahafuchu", version));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static async Task<AvailableUpdate?> FindUpdateAsync()
    {
        var endpoint = new Uri($"https://api.github.com/repos/{Repository}/releases/latest");
        using var response = await Client.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var release = await JsonDocument.ParseAsync(stream);

        var root = release.RootElement;
        if (!root.TryGetProperty("tag_name", out var tagElement))
            return null;

        var tag = tagElement.GetString()?.Trim();
        if (tag is null || !Version.TryParse(tag.TrimStart('v', 'V'), out var latest))
            return null;

        var current = typeof(Program).Assembly.GetName().Version ?? new Version(1, 0);
        if (latest <= current)
            return null;

        var expectedAsset = $"Nahafuchu-Setup-{latest.ToString(3)}.exe";
        if (!root.TryGetProperty("assets", out var assets))
            return null;

        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.TryGetProperty("name", out var nameElement)
                && string.Equals(nameElement.GetString(), expectedAsset, StringComparison.OrdinalIgnoreCase)
                && asset.TryGetProperty("browser_download_url", out var urlElement)
                && Uri.TryCreate(urlElement.GetString(), UriKind.Absolute, out var downloadUri))
            {
                return new AvailableUpdate(latest, downloadUri);
            }
        }

        throw new InvalidDataException($"The latest GitHub release does not contain {expectedAsset}.");
    }

    public static async Task<string> DownloadInstallerAsync(AvailableUpdate update)
    {
        var destination = Path.Combine(Path.GetTempPath(), $"Nahafuchu-Setup-{update.Version.ToString(3)}.exe");
        using var response = await Client.GetAsync(update.InstallerUri, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is > 300_000_000)
            throw new InvalidDataException("The installer download is larger than expected.");

        await using var source = await response.Content.ReadAsStreamAsync();
        await using var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        await source.CopyToAsync(target);
        await target.FlushAsync();
        return destination;
    }
}

