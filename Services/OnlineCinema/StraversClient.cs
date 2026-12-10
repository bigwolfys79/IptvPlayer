using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IptvPlayer.Services;

// Plain-HTTP client for the Alloha player (theatre.stravers.live family).
// Replaces the hidden-WebView2 interception: every embed page carries a
// one-time nonce in <meta name="viewporti"> and the full voiceover/season
// tree in the fileList JSON; POST /bnsi/movies/{fileId} signed with the
// Borth header (fingerprint hash + Borth(nonce)) answers the per-quality
// signed userplay masters. The nonce is single-use — a fresh embed GET
// must precede every file resolution
public static class StraversClient
{
    private const string FingerprintSeed = "iptvplayer||online-cinema||ru";

    private static string? _fingerprint;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    // Static CDN guard token (player bundle constant): every userplay request
    // carries "Authorizations: Bearer <this>" — verified live, same value the
    // browser player sends regardless of the /sarn+/vorf challenge outcome
    public const string GuardToken =
        "pXzvbyDGLYyB6VkwsWZDv3iMKZtsXNzpzRyxZUcsKHXxsSeaYakbo3hw9mBFRc5VQTpqAX6BW8aDEqyLaHYcXSQiV6KHYTVTK6MYRphNAy5sBjtrevqkDzKmLqNdfMZGEU9NELjmtKfZy3RNGzCd767sNh1mXEj4tCcvqndHtzmwAbZNkhm4ghDEasodotMBewypNQ56uotJAQGX11csfeRfBAPk8DcUWWkkqzxca8vbnEw12vUFbBzT6hz8ZB3F3dzUhUXoL2cr1WM1bXQArRCS1MUNMz3X5WDMMQoZKxj2AMTRqp7QQX4dDB9B7VzEZTmyFULhm1AcHHMkoMvSVvKYoBoAKLycYAgMHeD4ECJcGEAGpnkJhrV57zQ7";

    // CDN ban cooldown: when userplay starts 403-ing everything, further
    // probes only feed the ban — skip the provider until the window passes
    private static DateTime _cdnDeadUntil = DateTime.MinValue;

    public static bool CdnDead => DateTime.UtcNow < _cdnDeadUntil;

    public static TimeSpan CdnDeadRemains => _cdnDeadUntil - DateTime.UtcNow;

    public static void MarkCdnDead(int minutes = 10)
    {
        var wasAlive = _cdnDeadUntil < DateTime.UtcNow;
        _cdnDeadUntil = DateTime.UtcNow + TimeSpan.FromMinutes(minutes);
        if (wasAlive)
        {
            Serilog.Log.Information("Онлайн-кинотеатр: alloha CDN не отвечает (403) — cooldown {Min} мин.", minutes);
        }
    }

    public static void MarkCdnAlive()
    {
        if (_cdnDeadUntil > DateTime.UtcNow)
        {
            Serilog.Log.Information("Онлайн-кинотеатр: alloha CDN ожил — cooldown снят.");
        }

        _cdnDeadUntil = DateTime.MinValue;
    }

    public static bool IsAllohaEmbed(string embedHtml) =>
        embedHtml.Contains("const fileList", StringComparison.Ordinal) &&
        embedHtml.Contains("const userParam", StringComparison.Ordinal);

    // ---------- signature (ported from the player JS: YS + Yg + YX) ----------

    // Re-groups characters by the bit length of their position (high groups first)
    private static string YsTransform(string input)
    {
        if (input.Length <= 1)
        {
            return input;
        }

        var groups = 0;
        while (1 << groups < input.Length)
        {
            groups++;
        }

        int BitLength(int i)
        {
            if (i == 0)
            {
                return 0;
            }

            var n = 0;
            while (i > 0)
            {
                n++;
                i >>= 1;
            }

            return n;
        }

        var counts = new int[groups + 1];
        for (var i = 0; i < input.Length; i++)
        {
            counts[BitLength(i)]++;
        }

        var buckets = new string[groups + 1];
        var offset = 0;
        for (var w = groups; w >= 0; w--)
        {
            buckets[w] = input.Substring(offset, counts[w]);
            offset += counts[w];
        }

        var cursors = new int[groups + 1];
        var result = new char[input.Length];
        for (var i = 0; i < input.Length; i++)
        {
            var bucket = BitLength(i);
            result[i] = buckets[bucket][cursors[bucket]++];
        }

        return new string(result);
    }

    // Re-groups characters by the lowest set bit of their position (low first)
    private static string YgTransform(string input)
    {
        if (input.Length <= 1)
        {
            return input;
        }

        var groups = 0;
        while (1 << groups < input.Length)
        {
            groups++;
        }

        int BitIndex(int i)
        {
            if (i == 0)
            {
                return groups;
            }

            var n = 0;
            while ((i & 1) == 0)
            {
                n++;
                i >>= 1;
            }

            return n;
        }

        var counts = new int[groups + 1];
        for (var i = 0; i < input.Length; i++)
        {
            counts[BitIndex(i)]++;
        }

        var buckets = new string[groups + 1];
        var offset = 0;
        for (var w = 0; w <= groups; w++)
        {
            buckets[w] = input.Substring(offset, counts[w]);
            offset += counts[w];
        }

        var cursors = new int[groups + 1];
        var result = new char[input.Length];
        for (var i = 0; i < input.Length; i++)
        {
            var bucket = BitIndex(i);
            result[i] = buckets[bucket][cursors[bucket]++];
        }

        return new string(result);
    }

    // Prime-step 2 walking permutation over the next prime above length+1
    private static string YxTransform(string input)
    {
        if (input.Length <= 1)
        {
            return input;
        }

        static bool IsPrime(int n)
        {
            if (n < 2)
            {
                return false;
            }

            if (n % 2 == 0)
            {
                return n == 2;
            }

            for (var i = 3; i * i <= n; i += 2)
            {
                if (n % i == 0)
                {
                    return false;
                }
            }

            return true;
        }

        var modulus = input.Length + 1;
        while (!IsPrime(modulus))
        {
            modulus++;
        }

        var slots = new int[input.Length];
        var used = new bool[input.Length];
        var count = 0;
        var pos = 0;
        while (count < input.Length)
        {
            pos = (pos + 2) % modulus;
            if (pos < input.Length && !used[pos])
            {
                slots[count++] = pos;
                used[pos] = true;
            }
        }

        var result = new char[input.Length];
        for (var i = 0; i < input.Length; i++)
        {
            result[slots[i]] = input[i];
        }

        return new string(result);
    }

    // sha256 of device fingerprint parts joined with '||' (the player hashes
    // canvas/WebGL/timezone — the API never validates the contents, only the
    // shape and the nonce chain)
    private static string Fingerprint() =>
        _fingerprint ??= Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FingerprintSeed)))
            .ToLowerInvariant();

    // Borth = fingerprint hash + Borth(nonce) — internal for the test vectors
    internal static string BorthHeader(string nonce) =>
        Fingerprint() + "|" + YxTransform(YgTransform(YsTransform(nonce)));

    // ---------- embed page: nonce + voiceover tree ----------

    // One voiceover file of the tree: films carry quality buckets, series
    // episodes carry the file id directly per translation
    public sealed class AllohaLeaf
    {
        public string Label { get; init; } = string.Empty;

        public int Season { get; init; }

        public int Episode { get; init; }

        public string FileId { get; init; } = string.Empty;
    }

    public sealed record AllohaEmbed
    {
        public string Nonce { get; init; } = string.Empty;

        public string UserToken { get; init; } = string.Empty;

        public string Origin { get; init; } = string.Empty;

        public string EmbedUrl { get; init; } = string.Empty;

        public string Referer { get; init; } = string.Empty;

        // /stat registration fields (the player posts them before every bnsi;
        // without a stat for the lid the bnsi endpoint answers 404)
        public string TokenMovie { get; set; } = string.Empty;

        public string LoadId { get; set; } = string.Empty;

        // Session endpoint + key of the last bnsi answer (WS session that
        // pushes the edge_hash CDN tokens); empty until the first bnsi
        public string Pnr { get; set; } = string.Empty;

        public string Pnk { get; set; } = string.Empty;

        public List<AllohaLeaf> Leaves { get; init; } = [];
    }

    // GET the embed page and extract the one-time nonce + the voiceover tree
    public static async Task<AllohaEmbed?> FetchEmbedAsync(string embedUrl, string referer, CancellationToken ct)
    {
        string? html = null;
        if (await CurlHttp.GetAvailabilityAsync())
        {
            var result = await CurlHttp.GetAsync(embedUrl, referer, iframe: true, ct);
            if (result is { Status: 200 } && IsAllohaEmbed(result.Body))
            {
                html = result.Body;
            }
        }

        if (html == null && OnlineCinemaMethods.UseHttpClient)
        {
            try
            {
                using var msg = new HttpRequestMessage(HttpMethod.Get, embedUrl);
                msg.Headers.TryAddWithoutValidation("User-Agent", KinogoSite.UserAgent);
                msg.Headers.TryAddWithoutValidation("Referer", referer);
                msg.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "iframe");
                msg.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
                msg.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
                AddClientHints(msg);
                using var resp = await Http.SendAsync(msg, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct);
                    if (IsAllohaEmbed(body))
                    {
                        html = body;
                    }
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        return html == null ? null : ParseEmbed(html) is { } embed
            ? embed with
            {
                Origin = Uri.TryCreate(embedUrl, UriKind.Absolute, out var uri)
                    ? uri.GetLeftPart(UriPartial.Authority)
                    : embed.Origin,
                EmbedUrl = embedUrl,
                Referer = referer,
                // /stat registration: token_movie rides in the embed query,
                // loadId sits in userParam — both replayed verbatim
                TokenMovie = System.Text.RegularExpressions.Regex.Match(
                    embedUrl, @"token_movie=([0-9a-f]{16,64})").Groups[1].Value,
                LoadId = System.Text.RegularExpressions.Regex.Match(
                    html, @"loadId:\s*'([0-9a-f]{8,64})'").Groups[1].Value,
            }
            : null;
    }

    internal static AllohaEmbed? ParseEmbed(string html)
    {
        var nonce = System.Text.RegularExpressions.Regex.Match(
            html, @"name=""viewporti""\s+content=""(?<n>[^""]+)""").Groups["n"].Value;
        var token = System.Text.RegularExpressions.Regex.Match(
            html, @"const userParam\s*=\s*\{[^}]*token:\s*'(?<t>[^']+)'").Groups["t"].Value;
        var fileListMatch = System.Text.RegularExpressions.Regex.Match(
            html, @"const fileList = JSON\.parse\('(?<f>[^']+)'\)");
        if (nonce.Length == 0 || !fileListMatch.Success)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(fileListMatch.Groups["f"].Value);
            var root = doc.RootElement;
            var leaves = new List<AllohaLeaf>();
            if (root.TryGetProperty("all", out var all) && all.ValueKind == JsonValueKind.Object)
            {
                var isSerial = root.TryGetProperty("type", out var type) &&
                               type.GetString()?.Equals("serial", StringComparison.OrdinalIgnoreCase) == true;
                foreach (var level1 in all.EnumerateObject())
                {
                    if (level1.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (isSerial)
                    {
                        // all[season][episode][tNN] = {id, translation, ...}
                        if (!int.TryParse(level1.Name, out var season))
                        {
                            continue;
                        }

                        foreach (var episode in level1.Value.EnumerateObject())
                        {
                            if (episode.Value.ValueKind != JsonValueKind.Object ||
                                !int.TryParse(episode.Name, out var epNum))
                            {
                                continue;
                            }

                            foreach (var translation in episode.Value.EnumerateObject())
                            {
                                AddLeaf(leaves, translation.Value, season, epNum);
                            }
                        }
                    }
                    else
                    {
                        // all.theatrical/directors.tNN.QUALITY = {id, translation, ...}
                        var isDirectors = level1.Name.Equals("directors", StringComparison.OrdinalIgnoreCase);
                        foreach (var translation in level1.Value.EnumerateObject())
                        {
                            if (translation.Value.ValueKind != JsonValueKind.Object)
                            {
                                continue;
                            }

                            foreach (var quality in translation.Value.EnumerateObject())
                            {
                                AddLeaf(leaves, quality.Value, 0, 0, isDirectors);
                            }
                        }
                    }
                }
            }

            return new AllohaEmbed
            {
                Nonce = nonce,
                UserToken = token,
                Origin = string.Empty,
                Leaves = leaves
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AddLeaf(List<AllohaLeaf> leaves, JsonElement info, int season, int episode,
        bool directorsVersion = false)
    {
        if (info.ValueKind != JsonValueKind.Object ||
            !info.TryGetProperty("id", out var idEl))
        {
            return;
        }

        var id = idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64().ToString() : idEl.GetString();
        if (string.IsNullOrEmpty(id) || leaves.Any(l => l.FileId == id))
        {
            return;
        }

        var name = info.TryGetProperty("translation", out var t) ? t.GetString() ?? string.Empty : string.Empty;
        if (name.Length == 0)
        {
            return;
        }

        if (directorsVersion)
        {
            name += " · режиссёрская версия";
        }

        leaves.Add(new AllohaLeaf { Label = name, Season = season, Episode = episode, FileId = id });
    }

    // ---------- bnsi: signed master per quality ----------

    public sealed class AllohaTrack
    {
        public string Label { get; init; } = string.Empty;

        // Primary CDN quality map; the bnsi values carry "url1 or url2 or
        // url3" failover lists — the spare CDNs land in AlternateQualities
        public Dictionary<string, string> Qualities { get; set; } = new(StringComparer.Ordinal);

        public List<Dictionary<string, string>> AlternateQualities { get; set; } = [];

        // The bnsi answer lists EVERY audio of the file with its own signed
        // links; the server flags the requested one — playback must take it,
        // not the first entry, or a voiceover switch keeps the first audio
        public bool IsDefault { get; init; }
    }

    // The requested audio of a bnsi answer; the first one when none is flagged
    public static AllohaTrack? PickRequestedTrack(List<AllohaTrack> tracks)
    {
        if (tracks.Count == 0)
        {
            return null;
        }

        return tracks.FirstOrDefault(t => t.IsDefault) ?? tracks[0];
    }

    // hlsSource → per-quality tracks
    internal static List<AllohaTrack> ParseBnsiTracks(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var tracks = new List<AllohaTrack>();
        if (!doc.RootElement.TryGetProperty("hlsSource", out var sources) ||
            sources.ValueKind != JsonValueKind.Array)
        {
            return tracks;
        }

        foreach (var source in sources.EnumerateArray())
        {
            var label = source.TryGetProperty("label", out var l) ? l.GetString() ?? string.Empty : string.Empty;
            var track = new AllohaTrack
            {
                Label = label,
                // "default" arrives as a boolean or "1"/"true"
                IsDefault = source.TryGetProperty("default", out var d) &&
                            d.ValueKind switch
                            {
                                JsonValueKind.True => true,
                                JsonValueKind.Number => d.GetDouble() == 1,
                                JsonValueKind.String => d.GetString()?.ToLowerInvariant() is "true" or "1",
                                _ => false
                            }
            };
            if (source.TryGetProperty("quality", out var qualities) &&
                qualities.ValueKind == JsonValueKind.Object)
            {
                foreach (var q in qualities.EnumerateObject())
                {
                    var url = q.Value.GetString();
                    if (string.IsNullOrEmpty(url))
                    {
                        continue;
                    }

                    // quality values are failover lists "url1 or url2
                    // or url3" across CDN domains; a glued URL 400s on
                    // the very first segment — keep every set apart
                    var parts = url.Split(" or ");
                    for (var pi = 0; pi < parts.Length; pi++)
                    {
                        var u = parts[pi].Trim();
                        if (u.Length == 0)
                        {
                            continue;
                        }

                        if (pi == 0)
                        {
                            track.Qualities[q.Name] = u;
                        }
                        else
                        {
                            while (track.AlternateQualities.Count < pi)
                            {
                                track.AlternateQualities.Add(
                                    new Dictionary<string, string>(StringComparer.Ordinal));
                            }

                            track.AlternateQualities[pi - 1][q.Name] = u;
                        }
                    }
                }
            }

            if (track.Qualities.Count > 0)
            {
                tracks.Add(track);
            }
        }

        return tracks;
    }

    // POST /bnsi/movies/{fileId} — the embed nonce is single-use; on a stale
    // nonce (404) the embed page is fetched once more and the call retried
    public static async Task<(List<AllohaTrack> Tracks, string? NextNonce)?> ResolveFileAsync(
        AllohaEmbed embed, string fileId, CancellationToken ct)
    {
        var first = await PostBnsiAsync(embed, fileId, embed.Nonce, ct);
        if (first != null)
        {
            return first;
        }

        if (embed.EmbedUrl.Length == 0)
        {
            return null;
        }

        var fresh = await FetchEmbedAsync(embed.EmbedUrl, embed.Referer, ct);
        return fresh == null ? null : await PostBnsiAsync(fresh, fileId, fresh.Nonce, ct);
    }

    // Chromium-bridge fallback for the whole alloha chain: since 2026-11 the
    // endpoints reject non-browser TLS (curl gets a fake 404) and the embed
    // nonce is bound to the fetching client. The resolver assigns this
    // delegate = fetch from a stravers-origin page in the hidden WebView2;
    // args: (url, formBody|null → GET, headers) → (status, body)
    public static Func<string, string?, Dictionary<string, string>, CancellationToken,
        Task<(int Status, string Body)?>>? BridgePost;

    // Client hints browsers always send; stravers endpoints reject requests
    // without them with a fake 404
    private static void AddClientHints(HttpRequestMessage msg)
    {
        msg.Headers.TryAddWithoutValidation("sec-ch-ua", "\"Chromium\";v=\"158\", \"Not.A/Brand\";v=\"24\", \"Microsoft Edge\";v=\"158\"");
        msg.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
        msg.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
    }

    // POST /stat (load=links) like the player does before every bnsi; curl
    // first, HttpClient fallback — best effort, failures are logged only
    private static async Task SendStatAsync(AllohaEmbed embed, string fileId, CancellationToken ct)
    {
        if (embed.LoadId.Length == 0 || embed.TokenMovie.Length == 0)
        {
            return;
        }

        var domain = Uri.EscapeDataString(Uri.EscapeDataString(embed.Referer));
        var statBody = $"id={fileId}&token_movie={embed.TokenMovie}&token={embed.UserToken}" +
                       $"&domain={domain}&type=m&ab=false&load=links&lid={embed.LoadId}&ms=900";
        var statHeaders = new Dictionary<string, string>
        {
            ["X-Requested-With"] = "XMLHttpRequest",
            ["Accept"] = "application/json, text/javascript, */*; q=0.01"
        };

        if (await CurlHttp.GetAvailabilityAsync())
        {
            var stat = await CurlHttp.PostFormAsync(embed.Origin + "/stat", statBody,
                embed.Origin + "/", embed.Origin, ct, extraHeaders: statHeaders);
            Serilog.Log.Information("Онлайн-кинотеатр: alloha stat → {Status}.", stat?.Status ?? 0);
            if (stat is { Status: 200 })
            {
                return;
            }
        }

        if (!OnlineCinemaMethods.UseHttpClient)
        {
            return;
        }

        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Post, embed.Origin + "/stat")
            {
                Content = new StringContent(statBody, Encoding.UTF8, "application/x-www-form-urlencoded")
            };
            msg.Headers.TryAddWithoutValidation("User-Agent", KinogoSite.UserAgent);
            msg.Headers.TryAddWithoutValidation("Referer", embed.Origin + "/");
            msg.Headers.TryAddWithoutValidation("Origin", embed.Origin);
            msg.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            using var resp = await Http.SendAsync(msg, ct);
            Serilog.Log.Information("Онлайн-кинотеатр: alloha stat (http) → {Status}.", (int)resp.StatusCode);
        }
        catch (Exception)
        {
            // best effort
        }
    }

    private static async Task<(List<AllohaTrack> Tracks, string? NextNonce)?> PostBnsiAsync(
        AllohaEmbed embed, string fileId, string nonce, CancellationToken ct)
    {
        if (nonce.Length == 0)
        {
            return null;
        }

        var api = embed.Origin + "/bnsi/movies/" + fileId;
        var body = $"token={Uri.EscapeDataString(embed.UserToken)}&av1=false&autoplay=0&audio=&subtitle=";
        var extra = new Dictionary<string, string>
        {
            ["Borth"] = BorthHeader(nonce),
            ["X-Requested-With"] = "XMLHttpRequest",
            ["Accept"] = "application/json, text/javascript, */*; q=0.01"
        };

        string? responseBody = null;
        string? nextNonce = null;

        // /stat load registration precedes every bnsi in the player; the
        // endpoint answers a fake 404 when the lid was not registered
        await SendStatAsync(embed, fileId, ct);

        if (await CurlHttp.GetAvailabilityAsync())
        {
            var posted = await CurlHttp.PostFormAsync(api, body, embed.Origin + "/", embed.Origin, ct,
                extraHeaders: extra, captureHeaders: true);
            Serilog.Log.Information("Онлайн-кинотеатр: alloha bnsi (curl) {FileId} → {Status}, тело {Len} Б.",
                fileId, posted?.Status ?? 0, posted?.Body.Length ?? 0);
            if (posted is { Status: 200 } && posted.Body.Length > 0)
            {
                responseBody = posted.Body;
                nextNonce = posted.Headers.TryGetValue("Borth", out var b) && b.Length > 0 ? b : null;
            }
        }

        if (responseBody == null && OnlineCinemaMethods.UseHttpClient)
        {
            try
            {
                using var msg = new HttpRequestMessage(HttpMethod.Post, api)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded")
                };
                msg.Headers.TryAddWithoutValidation("User-Agent", KinogoSite.UserAgent);
                msg.Headers.TryAddWithoutValidation("Referer", embed.Origin + "/");
                msg.Headers.TryAddWithoutValidation("Origin", embed.Origin);
                msg.Headers.TryAddWithoutValidation("Borth", BorthHeader(nonce));
                msg.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                msg.Headers.TryAddWithoutValidation("Accept", "application/json, text/javascript, */*; q=0.01");
                AddClientHints(msg);
                using var resp = await Http.SendAsync(msg, ct);
                Serilog.Log.Information("Онлайн-кинотеатр: alloha bnsi (http) {FileId} → {Status}.",
                    fileId, (int)resp.StatusCode);
                if (resp.IsSuccessStatusCode)
                {
                    responseBody = await resp.Content.ReadAsStringAsync(ct);
                    nextNonce = resp.Headers.TryGetValues("Borth", out var values)
                        ? values.FirstOrDefault()
                        : null;
                }
            }
            catch (Exception)
            {
                responseBody = null;
            }
        }

        // TLS filter fallback: the endpoint 404s non-browser clients, and the
        // embed nonce is bound to the client that fetched it — so the whole
        // chain (embed → stat → bnsi) replays inside the hidden browser page.
        // A bnsi already in hand skips it: the replay can only 404 on the
        // spent nonce and feeds the server's request limit
        if (responseBody == null && BridgePost != null)
        {
            try
            {
                var bridgeHeaders = new Dictionary<string, string>
                {
                    ["X-Requested-With"] = "XMLHttpRequest",
                    ["Accept"] = "application/json, text/javascript, */*; q=0.01",
                    ["Content-Type"] = "application/x-www-form-urlencoded; charset=UTF-8"
                };

                // fresh embed from the browser client: its nonce is the one
                // the server ties stat/bnsi to
                var html = await BridgePost(embed.EmbedUrl, null, bridgeHeaders, ct);
                var fresh = html is { Status: 200, Body.Length: > 0 }
                    ? ParseEmbed(html.Value.Body) is { } parsed
                        ? parsed with
                        {
                            Origin = embed.Origin,
                            EmbedUrl = embed.EmbedUrl,
                            Referer = embed.Referer,
                            TokenMovie = System.Text.RegularExpressions.Regex.Match(
                                embed.EmbedUrl, @"token_movie=([0-9a-f]{16,64})").Groups[1].Value,
                            LoadId = System.Text.RegularExpressions.Regex.Match(
                                html.Value.Body, @"loadId:\s*'([0-9a-f]{8,64})'").Groups[1].Value,
                        }
                        : null
                    : null;
                Serilog.Log.Information(
                    "Онлайн-кинотеатр: alloha embed (мост): {Ok}, lid: {Lid}.",
                    fresh != null, fresh?.LoadId ?? "-");

                if (fresh != null && fresh.LoadId.Length > 0 && fresh.TokenMovie.Length > 0)
                {
                    var domain = Uri.EscapeDataString(Uri.EscapeDataString(embed.Referer));
                    var statBody = $"id={fileId}&token_movie={fresh.TokenMovie}&token={fresh.UserToken}" +
                                   $"&domain={domain}&type=m&ab=false&load=links&lid={fresh.LoadId}&ms=900";
                    var stat = await BridgePost(embed.Origin + "/stat", statBody, bridgeHeaders, ct);
                    Serilog.Log.Information("Онлайн-кинотеатр: alloha stat (мост) → {Status}.",
                        stat?.Status ?? 0);

                    var bnsiBody = $"token={fresh.UserToken}&av1=false&autoplay=0&audio=&subtitle=";
                    bridgeHeaders["Borth"] = BorthHeader(fresh.Nonce);
                    var bridged = await BridgePost(api, bnsiBody, bridgeHeaders, ct);
                    Serilog.Log.Information("Онлайн-кинотеатр: alloha bnsi (мост) {FileId} → {Status}, тело {Len} Б.",
                        fileId, bridged?.Status ?? 0, bridged?.Body.Length ?? 0);
                    if (bridged is { Status: 200 } && bridged.Value.Body.Length > 0)
                    {
                        responseBody = bridged.Value.Body;
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "Онлайн-кинотеатр: bnsi через мост не удался.");
            }
        }

        if (responseBody == null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            // session endpoints ride in every bnsi answer: WS handshake target
            if (doc.RootElement.TryGetProperty("pnr", out var pnrEl) &&
                doc.RootElement.TryGetProperty("pnk", out var pnkEl) &&
                pnrEl.GetString() is { Length: > 0 } pnr &&
                pnkEl.GetString() is { Length: > 0 } pnk)
            {
                embed.Pnr = pnr;
                embed.Pnk = pnk;
            }

            var tracks = ParseBnsiTracks(responseBody);
            return tracks.Count > 0 ? (tracks, nextNonce) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Human label for an hlsSource track: "(Russian) Dub (СинеЛаб СаундМикс)"
    // → "Дубляж (СинеЛаб СаундМикс)"
    public static string CleanTrackLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return "Озвучка";
        }

        var cleaned = System.Text.RegularExpressions.Regex.Replace(
            label, @"^\((?:Russian|English|Ukrainian|German|Spanish|French|Italian)\)\s*", string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        cleaned = cleaned switch
        {
            _ when cleaned.StartsWith("Dub", StringComparison.OrdinalIgnoreCase) =>
                "Дубляж" + cleaned[3..],
            _ when cleaned.StartsWith("MVO", StringComparison.OrdinalIgnoreCase) =>
                "Многоголосый" + cleaned[3..],
            _ when cleaned.StartsWith("VO", StringComparison.OrdinalIgnoreCase) =>
                "Закадровый" + cleaned[2..],
            _ when cleaned.StartsWith("Sub", StringComparison.OrdinalIgnoreCase) =>
                "Субтитры" + cleaned[3..],
            _ => cleaned
        };
        return cleaned.Length > 0 ? cleaned : label;
    }
}
