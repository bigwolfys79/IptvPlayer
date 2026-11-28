using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IptvPlayer.Services;

// Plain-HTTP client for the Veoveo player (player.shortener2.link balancer).
// The embed iframe URL carries movie_id; the catalog API answers metadata
// and the full episode/voiceover tree with pre-signed m3u8 links — no
// signatures needed on our side
public static class VeoveoClient
{
    private const string CatalogBase =
        "https://player.shortener2.link/balancer-api/proxy/playlists/catalog-api";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    // balancer-api/iframe?movie_id=...&token=...
    public static bool IsVeoveoEmbedUrl(string embedUrl) =>
        Uri.TryCreate(embedUrl, UriKind.Absolute, out var uri) &&
        uri.AbsolutePath.Contains("balancer-api/iframe", StringComparison.Ordinal);

    public static int? MovieIdFromUrl(string embedUrl)
    {
        var m = System.Text.RegularExpressions.Regex.Match(embedUrl, @"movie_id=(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var id) ? id : null;
    }

    private static async Task<string?> GetJsonAsync(string url, string? ancestorOrigin, CancellationToken ct)
    {
        if (await CurlHttp.GetAvailabilityAsync())
        {
            var result = await CurlHttp.GetAsync(url, ancestorOrigin, iframe: false, ct);
            if (result is { Status: 200 } &&
                (result.Body.StartsWith('[') || result.Body.StartsWith('{')))
            {
                return result.Body;
            }
        }

        if (!OnlineCinemaMethods.UseHttpClient)
        {
            return null;
        }

        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Get, url);
            msg.Headers.TryAddWithoutValidation("User-Agent", KinogoSite.UserAgent);
            if (!string.IsNullOrEmpty(ancestorOrigin))
            {
                msg.Headers.TryAddWithoutValidation("X-Ancestor-Origin", ancestorOrigin);
                msg.Headers.TryAddWithoutValidation("X-Parent-Referrer", ancestorOrigin + "/");
            }

            using var resp = await Http.SendAsync(msg, ct);
            return resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(ct) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Episode variant = one voiceover with a pre-signed m3u8 link
    public sealed class VeoveoVariant
    {
        public string Label { get; init; } = string.Empty;

        public string Url { get; init; } = string.Empty;
    }

    public sealed class VeoveoEpisode
    {
        public int Season { get; init; }

        public int Number { get; init; }

        public List<VeoveoVariant> Variants { get; init; } = [];
    }

    // Episode/variant tree for the movie id (films answer one entry)
    public static async Task<List<VeoveoEpisode>?> GetEpisodesAsync(int movieId, string? ancestorOrigin,
        CancellationToken ct)
    {
        var body = await GetJsonAsync($"{CatalogBase}/episodes?content-id={movieId}", ancestorOrigin, ct);
        if (body == null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<VeoveoEpisode>();
            var index = 0;
            foreach (var ep in doc.RootElement.EnumerateArray())
            {
                index++;
                var season = ep.TryGetProperty("season", out var s) &&
                             s.TryGetProperty("order", out var so) && so.ValueKind == JsonValueKind.Number
                    ? so.GetInt32()
                    : 0;
                var number = ep.TryGetProperty("order", out var o) && o.ValueKind == JsonValueKind.Number
                    ? o.GetInt32() + 1
                    : index;
                var variants = new List<VeoveoVariant>();
                if (ep.TryGetProperty("episodeVariants", out var vars) && vars.ValueKind == JsonValueKind.Array)
                {
                    foreach (var variant in vars.EnumerateArray())
                    {
                        var url = variant.TryGetProperty("filepath", out var f) ? f.GetString() ?? string.Empty : string.Empty;
                        if (!url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                        {
                            continue; // "Default" mp4 proxy rendition — playback uses HLS
                        }

                        var label = variant.TryGetProperty("title", out var t)
                            ? t.GetString() ?? string.Empty
                            : string.Empty;
                        if (label.Length == 0 || label.Equals("Default", StringComparison.OrdinalIgnoreCase))
                        {
                            label = "Оригинал";
                        }

                        variants.Add(new VeoveoVariant { Label = label, Url = url });
                    }
                }

                if (variants.Count > 0)
                {
                    result.Add(new VeoveoEpisode { Season = season, Number = number, Variants = variants });
                }
            }

            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Catalog metadata: is this movie a series?
    public static async Task<bool?> IsSeriesAsync(int movieId, string? ancestorOrigin, CancellationToken ct)
    {
        var body = await GetJsonAsync($"{CatalogBase}/contents/{movieId}", ancestorOrigin, ct);
        if (body == null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("contentType", out var type) &&
                   type.TryGetProperty("name", out var name) &&
                   (name.GetString() ?? string.Empty).Equals("Сериалы", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
