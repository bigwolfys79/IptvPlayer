using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace IptvPlayer.Services;

public interface IOnlineCinemaStreamResolver
{
    // Resolves a fresh stream URL from the film page at play time — CDN links
    // carry a date-bound token and expire, so they are never cached
    Task<OnlineCinemaStream?> ResolveAsync(string pageUrl, CancellationToken ct = default);

    // Film page of the last resolve whose only player is the site's own
    // browser-only player (video outside it is blocked) — null otherwise
    string? LastBrowserOnlyPageUrl { get; }

    // Resolves one voiceover leaf (season/episode selection) — POST
    // api/playlist/load with the leaf payload + master rendition parse
    Task<OnlineCinemaStream?> ResolveLeafAsync(string origin, string data, string embedUrl,
        CancellationToken ct = default);

    // Direct-MP4 download renditions of one voiceover leaf: POST
    // api/playlist/load for the download token, then api/player/download
    Task<List<OnlineCinemaDownloadOption>> GetDownloadOptionsAsync(string origin, string data, string embedUrl,
        CancellationToken ct = default);

    // Fresh HLS URL (mini-master for the quality, or the master) for an
    // nextembed-style film — used to restart/refresh HLS downloads whose
    // link token expired. episodeKey ("s<season>e<episode>") picks the exact
    // series episode
    Task<string?> ResolveFreshHlsUrlAsync(string pageUrl, string? quality, string? episodeKey = null,
        CancellationToken ct = default);

    // Fills a nextembed series leaf's Variants (mini-masters per quality) so
    // playback keeps the single audio track and the quality picker works
    Task EnrichNextEmbedLeafVariantsAsync(OnlineCinemaLeaf leaf, CancellationToken ct = default);
}


// Online-cinema stream resolution, fully browserless on the happy path:
// film page (same-origin WAF headers) -> embed iframe -> decoded
// "#2" playlist (CinemarDecoder) -> POST api/playlist/load -> master .m3u8.
// The hidden WebView2 (CDP clicks + browser-level m3u8 interception) remains
// the fallback for when the WAF blocks plain HTTP or the embed scheme changes.
public class OnlineCinemaStreamResolver : IOnlineCinemaStreamResolver
{
    // Film page whose only player is the site's browser-only player — the UI
    // shows a "watch in browser" hint instead of a generic resolve failure
    public string? LastBrowserOnlyPageUrl { get; private set; }

    private static readonly TimeSpan ClickInterval = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(60);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private bool _hadBrowserOnlyEmbed;

    // Set when at least one embed page was fetched over HTTP: the site is
    // reachable, so the browser fallback gets a shortened budget — its only
    // win there is an allplay hit, everything else keeps failing slowly
    private bool _httpEmbedsOpened;

    private readonly OnlineCinemaBrowserService _browser;
    private readonly LocalStreamProxy _proxy;
    private readonly ILogger _logger;

    public OnlineCinemaStreamResolver(OnlineCinemaBrowserService browser, LocalStreamProxy proxy,
        ILogger<OnlineCinemaStreamResolver> logger)
    {
        _browser = browser;
        _proxy = proxy;
        _logger = logger;
    }

    // One resolve at a time: parallel calls share the hidden browser and a
    // concurrent ShutdownAsync leaves the other with "Browser is not initialized"
    private readonly SemaphoreSlim _resolveGate = new(1, 1);

    public async Task<OnlineCinemaStream?> ResolveAsync(string pageUrl, CancellationToken ct = default)
    {
        await _resolveGate.WaitAsync(ct);
        try
        {
            return await ResolveGatedAsync(pageUrl, ct);
        }
        finally
        {
            _resolveGate.Release();
        }
    }

    private async Task<OnlineCinemaStream?> ResolveGatedAsync(string pageUrl, CancellationToken ct)
    {
        var http = await TryResolveHttpAsync(pageUrl, ct);
        if (http != null)
        {
            return http;
        }

        if (!OnlineCinemaMethods.UseWebView2)
        {
            return null; // hidden browser disabled in settings
        }

        _logger.LogInformation("Онлайн-кинотеатр: HTTP-резолв не удался — фолбэк на скрытый браузер: {Url}", pageUrl);
        return await ResolveViaBrowserAsync(pageUrl, ct);
    }

    // ---------- pure-HTTP path ----------

    private async Task<OnlineCinemaStream?> TryResolveHttpAsync(string pageUrl, CancellationToken ct)
    {
        try
        {
            var site = OnlineCinemaSites.ByUrl(pageUrl);
            if (site == null)
            {
                _logger.LogInformation(
                    "Онлайн-кинотеатр: адаптер для {Url} не найден (сайт не распознан) — резолв отменён.", pageUrl);
                return null;
            }

            if (!site.IsValidPageUrl(pageUrl))
            {
                return null;
            }

            _logger.LogInformation("Онлайн-кинотеатр: резолв по HTTP, движок curl={Curl}.",
                await CurlHttp.GetAvailabilityAsync());

            // Aggregator sites (kinopoisk → kinobox) key embeds by the film id
            // in the URL — the film page itself carries no players and may be
            // challenge-protected, so it is skipped entirely
            var preEmbeds = await site.TryExtractEmbedUrlsAsync(pageUrl, ct);
            List<string> embeds;
            if (preEmbeds != null)
            {
                embeds = preEmbeds.Take(6).ToList();
                _logger.LogInformation("Онлайн-кинотеатр: embed-ы из API адаптера: {Count} для {Url}.",
                    embeds.Count, pageUrl);
            }
            else
            {
                var filmHtml = await GetStringAsync(pageUrl, referer: site.BaseUrl + "/", iframe: false, ct);
                if (filmHtml == null || site.LooksLikeChallenge(filmHtml))
                {
                    _logger.LogInformation(
                        "Онлайн-кинотеатр: страница фильма по HTTP не получена ({Reason}): {Url}",
                        filmHtml == null ? "нет ответа" : "challenge", pageUrl);
                    return null;
                }

                embeds = site.ExtractEmbedUrls(filmHtml).Take(6).ToList();
            }
            _logger.LogInformation("Онлайн-кинотеатр: найдено embed-плееров: {Count} для {Url}.",
                embeds.Count, pageUrl);
            _hadBrowserOnlyEmbed = false;
            _httpEmbedsOpened = false;
            LastBrowserOnlyPageUrl = null;
            foreach (var embedUrl in embeds)
            {
                var stream = await TryResolveEmbedAsync(embedUrl, pageUrl, ct);
                if (stream != null)
                {
                    LastBrowserOnlyPageUrl = null;
                    _logger.LogInformation(
                        "Онлайн-кинотеатр: поток получен по HTTP для {Url} ({Kind}) — {Hit}",
                        pageUrl, stream.Playlist?.Seasons != null ? "сериал" : "фильм",
                        stream.Url.Length > 100 ? stream.Url[..100] : stream.Url);
                    return stream;
                }
            }

            if (_hadBrowserOnlyEmbed)
            {
                LastBrowserOnlyPageUrl = pageUrl;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: HTTP-резолв не удался для {Url}.", pageUrl);
        }

        return null;
    }

    // Resolves a single voiceover leaf (season/episode picker) — POST
    // api/playlist/load with its payload, then parse master renditions;
    // stravers leaves carry "stravers|pageUrl" as origin and the fileId as data
    public async Task<OnlineCinemaStream?> ResolveLeafAsync(string origin, string data, string embedUrl,
        CancellationToken ct = default)
    {
        if (origin.StartsWith("stravers", StringComparison.Ordinal))
        {
            var pageUrl = origin.Length > "stravers|".Length ? origin["stravers|".Length..] : string.Empty;
            return await ResolveStraversLeafAsync(data, embedUrl, pageUrl, ct);
        }

        var (url, _) = await PostPlaylistLoadAsync(origin, data, embedUrl, ct);
        if (url == null)
        {
            return null;
        }

        var stream = new OnlineCinemaStream { Url = url };
        CopyVariants(await GetVariantsAsync(url), stream.Variants);
        return stream;
    }

    // One stravers leaf: fresh embed (single-use nonce) → bnsi → per-quality
    // masters wrapped in the header proxy
    private async Task<OnlineCinemaStream?> ResolveStraversLeafAsync(string fileId, string embedUrl,
        string pageUrl, CancellationToken ct)
    {
        try
        {
            var embed = await StraversClient.FetchEmbedAsync(embedUrl, pageUrl, ct);
            if (embed == null)
            {
                return null;
            }

            var resolved = await StraversClient.ResolveFileAsync(embed, fileId, ct);
            if (resolved == null || resolved.Value.Tracks.Count == 0)
            {
                return null;
            }

            // every bnsi answer hands out a fresh WS session key — wait for
            // its token before the new file is played
            if (!await StartAllohaSessionReadyAsync(embed, resolved.Value.Tracks[0], ct))
            {
                _logger.LogInformation("Онлайн-кинотеатр: alloha — токен сессии не пришёл для {FileId}.", fileId);
                return null;
            }

            var track = resolved.Value.Tracks[0];
            var stream = new OnlineCinemaStream { Label = StraversClient.CleanTrackLabel(track.Label) };

            // bnsi orders the CDN failover lists arbitrarily and a sick mirror
            // 403s its whole signed set (live capture: r400 → 403, r402 → 200
            // with identical headers) — probe each group's best master and
            // hand the player a live host's variants; a dead bnsi set is
            // re-issued once from a fresh embed nonce, same as the web player
            for (var attempt = 0; ; attempt++)
            {
                if (await FillLiveAllohaVariantsAsync(embed, track, stream, ct))
                {
                    break;
                }

                if (attempt >= 1)
                {
                    _logger.LogInformation(
                        "Онлайн-кинотеатр: alloha мастер {FileId} мёртв в {N} наборах bnsi — отдаю основной как есть.",
                        fileId, attempt + 2);
                    WrapAllohaVariants(track.Qualities, embed.Origin, stream.Variants, embed.EmbedUrl);
                    stream.Url = BestAllohaVariant(stream.Variants, track.Qualities);
                    break;
                }

                await Task.Delay(600, ct);
                var retry = await StraversClient.ResolveFileAsync(embed, fileId, ct);
                if (retry == null || retry.Value.Tracks.Count == 0)
                {
                    _logger.LogInformation(
                        "Онлайн-кинотеатр: alloha повторный bnsi для {FileId} не отдал треков.", fileId);
                    WrapAllohaVariants(track.Qualities, embed.Origin, stream.Variants, embed.EmbedUrl);
                    stream.Url = BestAllohaVariant(stream.Variants, track.Qualities);
                    break;
                }

                track = retry.Value.Tracks[0];
                // the re-issued bnsi carries a fresh WS session key
                if (!await StartAllohaSessionReadyAsync(embed, track, ct))
                {
                    _logger.LogInformation(
                        "Онлайн-кинотеатр: alloha — токен сессии не пришёл для {FileId} (повтор).", fileId);
                }
            }

            return stream;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Онлайн-кинотеатр: stravers leaf resolve не удался: {FileId}", fileId);
            return null;
        }
    }

    // Registers the per-quality masters of one bnsi track behind the header
    // proxy (userplay CDNs answer plain requests; Origin/Referer for safety)
    private void WrapAllohaVariants(Dictionary<string, string> qualities, string origin,
        Dictionary<string, string> target, string? embedUrl = null)
    {
        var proxyHeaders = new Dictionary<string, string>
        {
            ["Origin"] = origin,
            ["User-Agent"] = KinogoSite.UserAgent,
            // the browser player sends the full embed URL as Referer
            ["Referer"] = embedUrl ?? origin + "/",
            // static player-bundle guard: the CDN validates its presence
            ["Authorizations"] = "Bearer " + StraversClient.GuardToken,
        };
        foreach (var (height, url) in qualities)
        {
            target[height + "p"] = _proxy.WrapUrlWithHeaders(url, proxyHeaders);
        }
    }

    // WS token session: bnsi answers carry pnr/pnk; the session pushes fresh
    // Accepts-Controls edge_hash values consumed by the proxy
    private static void StartAllohaSession(StraversClient.AllohaEmbed embed,
        StraversClient.AllohaTrack track)
    {
        if (string.IsNullOrEmpty(embed.Pnr) || string.IsNullOrEmpty(embed.Pnk))
        {
            Serilog.Log.Information("Онлайн-кинотеатр: bnsi без pnr/pnk — WS-сессия не запущена.");
            return;
        }

        var resolution = track.Qualities.Keys
            .Where(k => int.TryParse(k, out _))
            .Select(k => int.Parse(k))
            .DefaultIfEmpty(1080)
            .Max()
            .ToString();
        LocalStreamProxy.AllohaSessionHeaders = () => AllohaSession.Instance.Headers;
        _ = AllohaSession.Instance.StartAsync(embed.Pnr, embed.Pnk, resolution, CancellationToken.None);
    }

    // Same session start, but completes only once its first CDN token is
    // live: a master requested earlier is rejected by the CDN
    private static async Task<bool> StartAllohaSessionReadyAsync(StraversClient.AllohaEmbed embed,
        StraversClient.AllohaTrack track, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(embed.Pnr) || string.IsNullOrEmpty(embed.Pnk))
        {
            StartAllohaSession(embed, track);
            return true;
        }

        var resolution = track.Qualities.Keys
            .Where(k => int.TryParse(k, out _))
            .Select(k => int.Parse(k))
            .DefaultIfEmpty(1080)
            .Max()
            .ToString();
        LocalStreamProxy.AllohaSessionHeaders = () => AllohaSession.Instance.Headers;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            return await AllohaSession.Instance.StartReadyAsync(embed.Pnr, embed.Pnk, resolution, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    // GET/POST from the hidden browser page (same-origin fetch): the only
    // working path when stravers endpoints 404 non-browser TLS
    private async Task<(int Status, string Body)?> BridgePostBnsiAsync(
        string api, string? body, Dictionary<string, string> headers, CancellationToken ct)
    {
        if (!_browser.IsInitialized)
        {
            return null;
        }

        var payload = await _browser.BridgeFetchAsync(api, headers, ct, body == null ? null : "POST", body);
        if (payload is not { Length: > 0 })
        {
            return null;
        }

        return (200, Encoding.UTF8.GetString(payload));
    }

    // Quality set #0 = primary CDN, #1+ = the bnsi failover-list spares
    private static Dictionary<string, string>? QualitiesForGroup(
        StraversClient.AllohaTrack track, int group)
    {
        if (group == 0)
        {
            return track.Qualities.Count > 0 ? track.Qualities : null;
        }

        var idx = group - 1;
        return idx < track.AlternateQualities.Count && track.AlternateQualities[idx].Count > 0
            ? track.AlternateQualities[idx]
            : null;
    }

    // Probes the best master of every bnsi CDN group and copies the first
    // live group's variants into the stream; false = all groups dead
    private async Task<bool> FillLiveAllohaVariantsAsync(StraversClient.AllohaEmbed embed,
        StraversClient.AllohaTrack track, OnlineCinemaStream stream, CancellationToken ct)
    {
        for (var group = 0; ; group++)
        {
            var qualities = QualitiesForGroup(track, group);
            if (qualities == null)
            {
                return false;
            }

            var variants = new Dictionary<string, string>();
            WrapAllohaVariants(qualities, embed.Origin, variants, embed.EmbedUrl);
            var url = BestAllohaVariant(variants, qualities);
            if (url.Length > 0 && await IsPlayableUrlAsync(url, ct))
            {
                foreach (var (k, v) in variants)
                {
                    stream.Variants[k] = v;
                }

                stream.Url = url;
                return true;
            }

            _logger.LogInformation(
                "Онлайн-кинотеатр: alloha CDN-набор #{N} не отвечает — пробую следующий из failover-списка.",
                group + 1);
        }
    }

    // Highest-height variant URL, "Авто" master as fallback
    private static string BestAllohaVariant(Dictionary<string, string> variants,
        Dictionary<string, string> qualities)
    {
        var best = variants.Keys
            .Where(k => k.EndsWith('p') && int.TryParse(k[..^1], out _))
            .OrderByDescending(k => int.Parse(k[..^1]))
            .FirstOrDefault();
        return best != null ? variants[best] : qualities.Values.FirstOrDefault() ?? string.Empty;
    }

    // ---------- alloha / veoveo HTTP paths ----------

    private async Task<OnlineCinemaStream?> TryResolveAllohaHttpAsync(string embedUrl, string pageUrl,
        CancellationToken ct)
    {
        try
        {
            if (StraversClient.CdnDead)
            {
                // CDN ban window: skip without touching stravers at all —
                // probing a banned CDN only feeds the block
                _logger.LogInformation(
                    "Онлайн-кинотеатр: alloha CDN в cooldown ({Sec} с осталось) — сразу к следующему провайдеру.",
                    (int)(StraversClient.CdnDeadRemains.TotalSeconds));
                return null;
            }

            var embed = await StraversClient.FetchEmbedAsync(embedUrl, pageUrl, ct);
            if (embed == null || embed.Leaves.Count == 0)
            {
                _logger.LogInformation(
                    "Онлайн-кинотеатр: alloha embed не распознан (страница: {Embed}, листьев: {Leaves}).",
                    embed != null, embed?.Leaves.Count ?? 0);
                return null;
            }

            var isSerial = embed.Leaves.Any(l => l.Season > 0);
            var proxyOrigin = embed.Origin;

            // The hidden WebView2 must be up BEFORE bnsi: since 2026-11 the
            // endpoint 404s non-browser TLS — curl fails and the bridge POST
            // (same-origin fetch from a stravers page) is the working fallback
            if (OnlineCinemaMethods.UseWebView2)
            {
                try
                {
                    LocalStreamProxy.ChromiumBridgeFetch =
                        (url, hdrs, token) => _browser.BridgeFetchAsync(url, hdrs, token);
                    if (!_browser.IsInitialized)
                    {
                        await _browser.InitializeAsync();
                    }

                    await _browser.NavigateAsync(proxyOrigin + "/", ct);
                    StraversClient.BridgePost = BridgePostBnsiAsync;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Онлайн-кинотеатр: Chromium-мост не поднялся — bnsi пойдёт только по HTTP.");
                }
            }

            // Default leaf: a Russian translation of the film / the first
            // episode — the JSON order puts Original/Subtitles first sometimes
            var first = PickDefaultAllohaLeaf(embed.Leaves);
            var resolved = await StraversClient.ResolveFileAsync(embed, first.FileId, ct);
            if (resolved == null || resolved.Value.Tracks.Count == 0)
            {
                _logger.LogInformation(
                    "Онлайн-кинотеатр: alloha bnsi не отдал треки (nonce одноразовый или лимит): {FileId}",
                    first.FileId);
                return null;
            }

            var (tracks, _) = resolved.Value;
            var track = tracks[0];

            // CDN token session: bnsi answers carry pnr/pnk — the WS pushes
            // fresh edge_hash values that every userplay request must replay
            StartAllohaSession(embed, track);

            var defaultLeaf = new OnlineCinemaLeaf
            {
                Label = first.Label,
                Data = first.FileId,
                Origin = $"stravers|{pageUrl}",
                EmbedUrl = embedUrl
            };

            if (OnlineCinemaMethods.UseWebView2 && _browser.IsInitialized)
            {
                try
                {
                    // Direct bridge probe on the first master URL of the
                    // primary CDN — settles bridge-vs-CDN immediately
                    var probeUrl = track.Qualities.Values.FirstOrDefault() ?? string.Empty;
                    var probe = await _browser.BridgeFetchAsync(
                        probeUrl, new Dictionary<string, string>(), ct);
                    _logger.LogInformation(
                        "Онлайн-кинотеатр: проба моста мастера: {Result}.",
                        probe is { Length: > 0 } ? $"{probe.Length} Б OK" : "null (CDN или мост)");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Онлайн-кинотеатр: проба моста не удалась — проверка CDN пойдёт напрямую.");
                }
            }

            // Primary CDN first; the bnsi failover lists carry spare CDN
            // domains — try each set before declaring the provider dead
            var groupsTried = 0;
            var anyGroupLive = false;
            for (var group = 0; ; group++)
            {
                var qualities = QualitiesForGroup(track, group);
                if (qualities == null)
                {
                    break;
                }

                groupsTried++;
                WrapAllohaVariants(qualities, proxyOrigin, defaultLeaf.Variants, embedUrl);
                defaultLeaf.ResolvedUrl = BestAllohaVariant(defaultLeaf.Variants, qualities);
                if (await IsPlayableUrlAsync(defaultLeaf.ResolvedUrl!, ct))
                {
                    anyGroupLive = true;
                    break;
                }

                _logger.LogInformation(
                    "Онлайн-кинотеатр: alloha CDN #{N} мёртв — пробую резервный из failover-списка.", group + 1);
            }

            if (!anyGroupLive)
            {
                // Every CDN set 403s plain requests: the CDN session tokens
                // (Accepts-Controls/Authorizations) belong to the browser
                // player session — fall back to the hidden-browser
                // interception which plays inside that session and replays
                // the captured headers through the proxy
                if (OnlineCinemaMethods.UseWebView2)
                {
                    var site2 = OnlineCinemaSites.ByUrl(pageUrl);
                    var mirrorUrl = site2 != null
                        ? await site2.TryGetBrowserResolveUrlAsync(embedUrl, pageUrl, ct)
                        : null;
                    _logger.LogInformation(
                        "Онлайн-кинотеатр: alloha — перехват сеансового мастера через скрытый браузер: {Url}",
                        mirrorUrl ?? embedUrl);
                    var viaBrowser = await ResolveAllohaViaBrowserAsync(embedUrl, mirrorUrl, pageUrl, ct);
                    if (viaBrowser != null)
                    {
                        StraversClient.MarkCdnAlive();
                        return viaBrowser;
                    }
                }

                StraversClient.MarkCdnDead();
                _logger.LogInformation(
                    "Онлайн-кинотеатр: alloha CDN — все {N} наборов мертвы (403 на мастере), браузерный перехват не удался.",
                    groupsTried);
                return null;
            }

            StraversClient.MarkCdnAlive();

            var stream = new OnlineCinemaStream
            {
                Label = defaultLeaf.Label,
                Url = defaultLeaf.ResolvedUrl!,
            };
            if (isSerial)
            {
                var playlist = new OnlineCinemaPlaylist { Seasons = new List<OnlineCinemaSeason>() };
                foreach (var seasonGroup in embed.Leaves.Where(l => l.Season > 0)
                             .GroupBy(l => l.Season).OrderBy(g => g.Key))
                {
                    var season = new OnlineCinemaSeason { Label = $"Сезон {seasonGroup.Key}" };
                    foreach (var episodeGroup in seasonGroup.GroupBy(l => l.Episode).OrderBy(g => g.Key))
                    {
                        var episode = new OnlineCinemaEpisode { Label = $"Серия {episodeGroup.Key}" };
                        foreach (var leaf in episodeGroup)
                        {
                            episode.Voiceovers.Add(leaf.FileId == first.FileId
                                ? defaultLeaf
                                : new OnlineCinemaLeaf
                                {
                                    Label = leaf.Label,
                                    Data = leaf.FileId,
                                    Origin = $"stravers|{pageUrl}",
                                    EmbedUrl = embedUrl
                                });
                        }

                        season.Episodes.Add(episode);
                    }

                    playlist.Seasons.Add(season);
                }

                stream.Playlist = playlist;
                CopyVariants(defaultLeaf.Variants, stream.Variants);
            }
            else
            {
                var playlist = new OnlineCinemaPlaylist { Voiceovers = [defaultLeaf] };
                foreach (var leaf in embed.Leaves.Where(l => l.FileId != first.FileId).Take(11))
                {
                    playlist.Voiceovers.Add(new OnlineCinemaLeaf
                    {
                        Label = leaf.Label,
                        Data = leaf.FileId,
                        Origin = $"stravers|{pageUrl}",
                        EmbedUrl = embedUrl
                    });
                }

                stream.Playlist = playlist;
                CopyVariants(defaultLeaf.Variants, stream.Variants);
            }

            if (!await IsPlayableUrlAsync(stream.Url, ct))
            {
                _logger.LogInformation(
                    "Онлайн-кинотеатр: alloha ссылка мертва (CDN не ответил), пробую следующего провайдера.");
                return null;
            }

            _logger.LogInformation(
                "Онлайн-кинотеатр: alloha поток по HTTP ({Kind}, озвучек: {Voices}) — {Hit}",
                isSerial ? "сериал" : "фильм",
                isSerial ? embed.Leaves.Count : playlistVoiceoverCount(stream.Playlist),
                stream.Url.Length > 90 ? stream.Url[..90] : stream.Url);
            return stream;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Онлайн-кинотеатр: alloha HTTP-резолв упал: {Url}", embedUrl);
            return null;
        }
    }

    private static int playlistVoiceoverCount(OnlineCinemaPlaylist? playlist) =>
        playlist?.Voiceovers?.Count ?? 0;

    // Non-Russian markers push a leaf to the tail of the default-leaf pick
    private static readonly string[] NonRussianLeafMarkers =
        ["субтитр", "оригинал", "original", "english", "украинск", "ukrainian", "sub"];

    private static StraversClient.AllohaLeaf PickDefaultAllohaLeaf(List<StraversClient.AllohaLeaf> leaves)
    {
        // Films: any leaf; series: only the lowest season/episode's leaves —
        // a cross-episode pick would resolve the wrong episode
        var firstEpisode = leaves.Where(l => l.Season > 0)
            .OrderBy(l => l.Season).ThenBy(l => l.Episode).FirstOrDefault();
        var scope = firstEpisode == null
            ? leaves
            : leaves.Where(l => l.Season == firstEpisode.Season && l.Episode == firstEpisode.Episode).ToList();
        return scope.FirstOrDefault(l => !NonRussianLeafMarkers.Any(
                   m => l.Label.Contains(m, StringComparison.OrdinalIgnoreCase))) ?? scope[0];
    }

    private async Task<OnlineCinemaStream?> TryResolveVeoveoHttpAsync(string embedUrl, string pageUrl,
        CancellationToken ct)
    {
        try
        {
            var movieId = VeoveoClient.MovieIdFromUrl(embedUrl);
            if (movieId == null)
            {
                return null;
            }

            var ancestor = Uri.TryCreate(pageUrl, UriKind.Absolute, out var page)
                ? page.GetLeftPart(UriPartial.Authority)
                : null;
            var isSeries = await VeoveoClient.IsSeriesAsync(movieId.Value, ancestor, ct);
            var episodes = await VeoveoClient.GetEpisodesAsync(movieId.Value, ancestor, ct);
            if (episodes == null || episodes.Count == 0)
            {
                return null;
            }

            OnlineCinemaLeaf BuildLeaf(VeoveoClient.VeoveoVariant variant) =>
                new()
                {
                    Label = variant.Label,
                    ResolvedUrl = variant.Url,
                    Origin = "veoveo",
                    EmbedUrl = embedUrl
                };

            var stream = new OnlineCinemaStream { Label = "поток" };
            if (isSeries == true)
            {
                var playlist = new OnlineCinemaPlaylist { Seasons = new List<OnlineCinemaSeason>() };
                foreach (var seasonGroup in episodes.GroupBy(e => e.Season).OrderBy(g => g.Key))
                {
                    var season = new OnlineCinemaSeason { Label = $"Сезон {seasonGroup.Key}" };
                    foreach (var episode in seasonGroup.OrderBy(e => e.Number))
                    {
                        var ep = new OnlineCinemaEpisode { Label = $"Серия {episode.Number}" };
                        foreach (var variant in episode.Variants)
                        {
                            ep.Voiceovers.Add(BuildLeaf(variant));
                        }

                        if (ep.Voiceovers.Count > 0)
                        {
                            season.Episodes.Add(ep);
                        }
                    }

                    if (season.Episodes.Count > 0)
                    {
                        playlist.Seasons.Add(season);
                    }
                }

                if (playlist.Seasons.Count == 0)
                {
                    return null;
                }

                stream.Url = playlist.Seasons[0].Episodes[0].Voiceovers[0].ResolvedUrl!;
                stream.Playlist = playlist;
            }
            else
            {
                var playlist = new OnlineCinemaPlaylist { Voiceovers = [] };
                foreach (var variant in episodes[0].Variants)
                {
                    playlist.Voiceovers.Add(BuildLeaf(variant));
                }

                if (playlist.Voiceovers.Count == 0)
                {
                    return null;
                }

                stream.Url = playlist.Voiceovers[0].ResolvedUrl!;
                stream.Playlist = playlist;
            }

            CopyVariants(await GetVariantsAsync(stream.Url), stream.Variants);
            if (!await IsPlayableUrlAsync(stream.Url, ct))
            {
                return null;
            }

            _logger.LogInformation(
                "Онлайн-кинотеатр: veoveo поток по HTTP ({Kind}) — {Hit}",
                stream.Playlist?.Seasons != null ? "сериал" : "фильм",
                stream.Url.Length > 90 ? stream.Url[..90] : stream.Url);
            return stream;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Онлайн-кинотеатр: veoveo HTTP-резолв упал: {Url}", embedUrl);
            return null;
        }
    }

    // Direct-MP4 download renditions of one voiceover leaf: the playlist/load
    // response carries a "download" token, api/player/download turns it into
    // the download-window HTML with one link per quality
    public async Task<List<OnlineCinemaDownloadOption>> GetDownloadOptionsAsync(string origin, string data,
        string embedUrl, CancellationToken ct = default)
    {
        var (_, token) = await PostPlaylistLoadAsync(origin, data, embedUrl, ct);
        if (string.IsNullOrWhiteSpace(token))
        {
            _logger.LogInformation("Онлайн-кинотеатр: в ответе playlist/load нет download-токена.");
            return [];
        }

        var html = await PostApiAsync(origin, "/api/player/download", JsonSerializer.Serialize(token), embedUrl, ct);
        if (html == null)
        {
            return [];
        }

        return ParseDownloadWindowHtml(ExtractDownloadWindowHtml(html));
    }

    // api/player/download answers either a JSON array ["<html>", ...] or the
    // raw HTML — reduce both to the window markup
    private static string ExtractDownloadWindowHtml(string body)
    {
        var trimmed = body.TrimStart();
        if (trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Array &&
                    doc.RootElement.GetArrayLength() > 0 &&
                    doc.RootElement[0].ValueKind == JsonValueKind.String)
                {
                    return doc.RootElement[0].GetString() ?? string.Empty;
                }
            }
            catch (JsonException)
            {
                // Not a JSON array — treat the body as raw HTML below
            }
        }

        return body;
    }

    // The window markup labels are shifted (anchor text may not match the
    // file) — the quality is taken from the URL suffix, /1080.mp4 -> "1080p"
    public static List<OnlineCinemaDownloadOption> ParseDownloadWindowHtml(string html)
    {
        var options = new List<OnlineCinemaDownloadOption>();
        if (string.IsNullOrEmpty(html))
        {
            return options;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Text.RegularExpressions.Match match in
                 System.Text.RegularExpressions.Regex.Matches(
                     html, @"<a\s+href=""(?<url>[^""]+\.mp4[^""]*)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            var url = match.Groups["url"].Value;
            if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var height = System.Text.RegularExpressions.Regex.Match(url, @"/(?<h>\d{3,4})\.mp4$");
            if (!height.Success || !seen.Add(height.Groups["h"].Value))
            {
                continue;
            }

            options.Add(new OnlineCinemaDownloadOption
            {
                Quality = height.Groups["h"].Value + "p",
                Url = url
            });
        }

        return options.OrderByDescending(o => int.Parse(o.Quality[..^1])).ToList();
    }

    // Rebuild one mini-master per quality: header + the primary EXT-X-MEDIA
    // audio group line + that single variant, served through the local proxy.
    // Audio renditions of the first EXT-X-MEDIA group (document order) plus
    // every video rendition bound to it; null when the master has no group
    private (List<string> AudioLines, string GroupId, List<(string Inf, string Url)> Renditions)?
        ParseAudioGroup(string master, Uri masterUri)
    {
        string? groupId = null;
        var audioLines = new List<string>();
        var renditions = new List<(string Inf, string Url)>();
        string? pendingInf = null;
        foreach (var rawLine in master.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA", StringComparison.Ordinal))
            {
                var group = System.Text.RegularExpressions.Regex.Match(
                    line, @"GROUP-ID=""(?<g>[^""]+)""");
                if (groupId == null)
                {
                    groupId = group.Success ? group.Groups["g"].Value : string.Empty;
                }

                if (group.Success && group.Groups["g"].Value == groupId)
                {
                    audioLines.Add(line);
                }
            }
            else if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                pendingInf = line;
            }
            else if (!line.StartsWith('#') && pendingInf != null)
            {
                renditions.Add((pendingInf, new Uri(masterUri, line).ToString()));
                pendingInf = null;
            }
        }

        return groupId == null ? null : (audioLines, groupId, renditions);
    }

    // Registers a local mini-master: one audio member + one video rendition
    private string RegisterMiniMaster(string audioLine, string inf, string url)
    {
        var miniMaster = "#EXTM3U\n" + audioLine + "\n" + inf + "\n" + url + "\n";
        return _proxy.RegisterText(miniMaster, ".m3u8");
    }

    // Video renditions of the group deduped by resolution, first wins —
    // variants bound to other (failover) audio groups are skipped
    private List<(string Quality, string Inf, string Url)> GroupVariants(
        (List<string> AudioLines, string GroupId, List<(string Inf, string Url)> Renditions) group)
    {
        var result = new List<(string Quality, string Inf, string Url)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (inf, url) in group.Renditions)
        {
            var resolution = System.Text.RegularExpressions.Regex.Match(
                inf, @"RESOLUTION=(?<r>\d+x\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!resolution.Success || !seen.Add(resolution.Groups["r"].Value))
            {
                continue;
            }

            var audioAttr = System.Text.RegularExpressions.Regex.Match(
                inf, @"AUDIO=""(?<g>[^""]+)""");
            if (audioAttr.Success && audioAttr.Groups["g"].Value != group.GroupId)
            {
                continue;
            }

            var dims = resolution.Groups["r"].Value.Split('x');
            var quality = int.TryParse(dims[0], out var variantWidth) &&
                          int.TryParse(dims[1], out var variantHeight)
                ? StreamService.HlsQualityLabel(variantWidth, variantHeight)
                : dims[1] + "p";
            result.Add((quality, inf, url));
        }

        return result;
    }

    private void BuildAudioGroupMasters(string master, Uri masterUri,
        Dictionary<string, string> variants)
    {
        try
        {
            if (ParseAudioGroup(master, masterUri) is not { } group ||
                group.AudioLines.FirstOrDefault() is not { Length: > 0 } audioLine)
            {
                return;
            }

            // The child playlists stay on the CDN (absolute URLs); switching quality
            // plays the mini-master, so audio survives the switch. Failover duplicate
            // groups and renditions are dropped — they only produce identical audio
            // tracks in the picker
            foreach (var (quality, inf, url) in GroupVariants(group))
            {
                var local = RegisterMiniMaster(audioLine, inf, url);
                if (local.Length > 0)
                {
                    variants[quality] = local;
                }
            }
        }
        catch (Exception)
        {
            // Mini-masters are an enhancement — playback falls back to the
            // plain master link
        }
    }

    // Voiceover menu labels of the site player: the embed config carries
    // audio: {"names":["Рус. Дублированный", ...]} aligned with the master's
    // EXT-X-MEDIA members by index. Null when the config has no names
    internal static List<string>? ExtractAudioNames(string embedHtml)
    {
        var names = System.Text.RegularExpressions.Regex.Match(
            embedHtml, @"audio:\s*\{\s*""names""\s*:\s*\[(?<items>[^\]]*)\]");
        if (!names.Success)
        {
            return null;
        }

        var result = new List<string>();
        foreach (System.Text.RegularExpressions.Match item in
                 System.Text.RegularExpressions.Regex.Matches(
                     names.Groups["items"].Value, @"""(?<n>(?:[^""\\]|\\.)*)"""))
        {
            var value = item.Groups["n"].Value
                .Replace("\\/", "/").Replace("\\\"", "\"").Replace("\\\\", "\\");
            result.Add(value);
        }

        return result.Count > 0 ? result : null;
    }

    // Human label for an EXT-X-MEDIA audio member: language wins, NAME fallback
    private static string AudioTrackLabel(string mediaLine)
    {
        var lang = System.Text.RegularExpressions.Regex.Match(
            mediaLine, @"LANGUAGE=""(?<l>[^""]+)""").Groups["l"].Value.ToLowerInvariant();
        var label = lang switch
        {
            "ru" or "ru-ru" => "Русский",
            "uk" or "uk-ua" or "ua" => "Украинский",
            "en" or "en-us" => "Английский",
            _ => string.Empty
        };
        if (label.Length > 0)
        {
            return label;
        }

        var name = System.Text.RegularExpressions.Regex.Match(
            mediaLine, @"NAME=""(?<n>[^""]+)""").Groups["n"].Value.Trim();
        return name.Length > 0 ? name : "Аудио";
    }

    // Films with a multi-member audio group (rus/ukr): each member becomes a
    // voiceover leaf, so the existing picker switches audio tracks with the
    // position preserved. Null when the group has a single member.
    // audioNames are the site player's menu labels (embed config's
    // audio.names) aligned with the master's members by index
    private OnlineCinemaPlaylist? BuildAudioVoiceoverPlaylist(string master, Uri masterUri,
        List<string>? audioNames)
    {
        try
        {
            if (ParseAudioGroup(master, masterUri) is not { } group)
            {
                return null;
            }

            var playlist = new OnlineCinemaPlaylist();
            var memberIndex = -1;
            foreach (var audioLine in group.AudioLines)
            {
                if (audioLine.Contains(@"TYPE=""SUBTITLES""", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                memberIndex++;
                var siteName = audioNames is { Count: > 0 } && memberIndex < audioNames.Count
                    ? CleanTrackLabel(audioNames[memberIndex])
                    : string.Empty;
                var leaf = new OnlineCinemaLeaf
                {
                    Label = siteName.Length > 0 ? siteName : AudioTrackLabel(audioLine)
                };
                foreach (var (quality, inf, url) in GroupVariants(group))
                {
                    var local = RegisterMiniMaster(audioLine, inf, url);
                    if (local.Length > 0)
                    {
                        leaf.Variants[quality] = local;
                    }
                }

                if (leaf.Variants.Count == 0)
                {
                    continue;
                }

                // Default leaf URL: the top-rendition mini-master of this track
                var best = leaf.Variants.Keys
                    .Where(k => k.EndsWith('p') && int.TryParse(k[..^1], out _))
                    .OrderByDescending(k => int.Parse(k[..^1]))
                    .FirstOrDefault() ?? leaf.Variants.Keys.First();
                leaf.ResolvedUrl = leaf.Variants[best];
                playlist.Voiceovers ??= new List<OnlineCinemaLeaf>();
                playlist.Voiceovers.Add(leaf);
            }

            return playlist.Voiceovers is { Count: > 1 } ? playlist : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Re-resolves the film page and returns a fresh HLS URL for the stored
    // quality (mini-master via proxy, or the master itself)
    public async Task<string?> ResolveFreshHlsUrlAsync(string pageUrl, string? quality, string? episodeKey = null,
        CancellationToken ct = default)
    {
        try
        {
            var site = OnlineCinemaSites.ByUrl(pageUrl);
            if (site == null)
            {
                return null; // unknown host — nothing to re-resolve
            }

            var filmHtml = await GetStringAsync(pageUrl, site.BaseUrl + "/", false, ct);
            if (filmHtml == null || site.LooksLikeChallenge(filmHtml))
            {
                return null;
            }

            foreach (var embedUrl in site.ExtractEmbedUrls(filmHtml).Take(6))
            {
                var embedHtml = await GetStringAsync(embedUrl, pageUrl, true, ct);
                if (embedHtml == null)
                {
                    continue;
                }

                var hls = System.Text.RegularExpressions.Regex.Match(
                    embedHtml, @"hls:\s*""(?<url>[^""]+\.m3u8[^""]*)""");
                if (!hls.Success)
                {
                    continue;
                }

                var masterUrl = hls.Groups["url"].Value.Replace("\\/", "/");

                // Series: resolve the stored episode inside the fresh config
                var seasonsJson = ExtractJsonArray(embedHtml, "seasons:[");
                if (seasonsJson != null)
                {
                    var probe = new OnlineCinemaStream();
                    if (BuildNextEmbedSeries(seasonsJson, probe) && probe.Playlist?.Seasons is { } ss)
                    {
                        foreach (var season in ss)
                        {
                            foreach (var episode in season.Episodes)
                            {
                                foreach (var leaf in episode.Voiceovers)
                                {
                                    if (episodeKey == null ||
                                        $"s{leaf.SeasonNumber}e{leaf.EpisodeNumber}" == episodeKey)
                                    {
                                        return leaf.ResolvedUrl;
                                    }
                                }
                            }
                        }
                    }

                    continue;
                }

                try
                {
                    var master = await Http.GetStringAsync(masterUrl);
                    var variants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (master.Contains("#EXT-X-MEDIA"))
                    {
                        BuildAudioGroupMasters(master, new Uri(masterUrl), variants);
                    }
                    else
                    {
                        variants = StreamService.ParseHlsMasterVariants(master, new Uri(masterUrl));
                    }

                    if (!string.IsNullOrEmpty(quality) && variants.TryGetValue(quality, out var fresh))
                    {
                        return fresh;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Онлайн-кинотеатр: не удалось разобрать мастер для докачки.");
                }

                return masterUrl;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Онлайн-кинотеатр: не удалось обновить HLS-ссылку для {Url}.", pageUrl);
        }

        return null;
    }

    // Extracts the balanced JSON array that follows the marker (inclusive)
    private static string? ExtractJsonArray(string html, string marker)
    {
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            // Some players space the property out (embf: "seasons: [") —
            // match name + colon + bracket with any whitespace between
            var loose = System.Text.RegularExpressions.Regex.Match(
                html, System.Text.RegularExpressions.Regex.Escape(marker.Split(':')[0]) +
                @"\s*:\s*\[");
            if (!loose.Success)
            {
                return null;
            }

            start = loose.Index;
            marker = loose.Value;
        }

        start += marker.Length - 1; // at the opening '['
        var depth = 0;
        var inString = false;
        for (var i = start; i < html.Length; i++)
        {
            var c = html[i];
            if (inString)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }
            }
            else if (c == '"')
            {
                inString = true;
            }
            else if (c == '[')
            {
                depth++;
            }
            else if (c == ']')
            {
                depth--;
                if (depth == 0)
                {
                    return html.Substring(start, i - start + 1);
                }
            }
        }

        return null;
    }

    // Builds the seasons/episodes tree from the nextembed config's
    // "seasons":[...] array. Each episode is a pre-resolved leaf carrying its
    // own master .m3u8 from the provider
    private static bool BuildNextEmbedSeries(string seasonsJson, OnlineCinemaStream stream)
    {
        try
        {
            using var doc = JsonDocument.Parse(seasonsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var seasons = new List<(int Num, OnlineCinemaSeason Season)>();
            foreach (var s in doc.RootElement.EnumerateArray())
            {
                var seasonNum = s.TryGetProperty("season", out var sv) && sv.ValueKind == JsonValueKind.Number
                    ? sv.GetInt32()
                    : 0;
                var season = new OnlineCinemaSeason { Label = $"Сезон {seasonNum}" };
                if (s.TryGetProperty("episodes", out var eps) && eps.ValueKind == JsonValueKind.Array)
                {
                    var parsed = new List<(int Num, OnlineCinemaEpisode Episode)>();
                    var index = 0;
                    foreach (var ep in eps.EnumerateArray())
                    {
                        index++;
                        var hls = ep.TryGetProperty("hls", out var h) ? h.GetString() : null;
                        if (string.IsNullOrEmpty(hls))
                        {
                            continue;
                        }

                        var num = ep.TryGetProperty("episode", out var ev) &&
                                  int.TryParse(ev.GetString(), out var n)
                            ? n
                            : index;
                        var audio = string.Empty;
                        if (ep.TryGetProperty("audio", out var au) &&
                            au.TryGetProperty("names", out var names) &&
                            names.ValueKind == JsonValueKind.Array)
                        {
                            audio = string.Join(", ", names.EnumerateArray()
                                .Select(x => x.GetString() ?? string.Empty)
                                .Where(x => x.Length > 0));
                        }

                        var episode = new OnlineCinemaEpisode { Label = $"Серия {num}" };
                        episode.Voiceovers.Add(new OnlineCinemaLeaf
                        {
                            Label = audio.Length > 0 ? audio : "Оригинал",
                            ResolvedUrl = hls,
                            SeasonNumber = seasonNum,
                            EpisodeNumber = num
                        });
                        parsed.Add((num, episode));
                    }

                    foreach (var (_, episode) in parsed.OrderBy(e => e.Num))
                    {
                        season.Episodes.Add(episode);
                    }
                }

                if (season.Episodes.Count > 0)
                {
                    seasons.Add((seasonNum, season));
                }
            }

            if (seasons.Count == 0)
            {
                return false;
            }

            var ordered = seasons.OrderBy(s => s.Num).ToList();
            stream.Playlist = new OnlineCinemaPlaylist
            {
                Seasons = ordered.Select(s => s.Season).ToList()
            };
            // Default start: the lowest season, its first episode
            stream.Url = ordered[0].Season.Episodes[0].Voiceovers[0].ResolvedUrl!;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Fetches the episode's master playlist and caches per-quality
    // mini-masters (single audio group) on the leaf. Returns the playback URL
    // for the best rendition — mirroring the film path
    public async Task EnrichNextEmbedLeafVariantsAsync(OnlineCinemaLeaf leaf, CancellationToken ct = default)
    {
        if (leaf.ResolvedUrl == null || leaf.Variants.Count > 0 || !string.IsNullOrEmpty(leaf.Data))
        {
            return;
        }

        try
        {
            var master = await Http.GetStringAsync(leaf.ResolvedUrl);
            var variants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (master.Contains("#EXT-X-MEDIA"))
            {
                BuildAudioGroupMasters(master, new Uri(leaf.ResolvedUrl), variants);
            }
            else
            {
                variants = StreamService.ParseHlsMasterVariants(master, new Uri(leaf.ResolvedUrl));
            }

            foreach (var kv in variants)
            {
                leaf.Variants[kv.Key] = kv.Value;
            }

            leaf.Variants["Авто"] = leaf.ResolvedUrl;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: не удалось обогатить варианты эпизода.");
        }
    }

    // Страница гейта — единственный запакованный eval и ни одного маркера
    // плеера (Cinemar( / "file":"# / hls: / seasons:[)
    private static bool IsCinemarGate(string html) =>
        html.Contains("eval(function(c,m,r)", StringComparison.Ordinal) &&
        !html.Contains("Cinemar(", StringComparison.Ordinal);

    // Гейт решается самим сайтом: его скрипт вычисляет поля формы в onsubmit.
    // Скриптовый клик по submit-кнопке отправляет форму (POST на тот же URL)
    // и приводит к странице плеера — жду в ней маркер Cinemar(
    private async Task<string?> SolveCinemarGateAsync(string embedUrl, CancellationToken ct)
    {
        if (!_browser.IsInitialized)
        {
            _logger.LogInformation("Онлайн-кинотеатр: скрытый браузер не инициализирован, гейт непроходим.");
            return null;
        }

        if (!await _browser.NavigateAsync(embedUrl, ct))
        {
            return null;
        }

        var clicked = await _browser.RunScriptAsync(
            "(function(){var b=document.querySelector('form button[type=submit]')||document.querySelector('form button');" +
            "if(b){b.click();return 'clicked';}return 'no-button';})()", ct);
        _logger.LogInformation("Онлайн-кинотеатр: клик-гейт: {Result}.", clicked ?? "скрипт не выполнен");

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(700, ct);
            var html = await _browser.RunScriptAsync("document.documentElement.outerHTML", ct);
            if (!string.IsNullOrEmpty(html) && html.Contains("Cinemar(", StringComparison.Ordinal))
            {
                return html;
            }
        }

        return null;
    }

    // Alloha/stravers: the embed's service worker rewrites the manifest
    // request into a signed userplay CDN link — plain HTTP cannot reproduce
    // the signature, but the signed master IS playable outside the browser
    // (curl verified live: master/variant/segments all 200). The hidden
    // browser loads the embed once, the interception catches the master. The
    // kinopoisk adapter appends the voiceover name as a URL fragment
    private async Task<OnlineCinemaStream?> ResolveAllohaViaBrowserAsync(
        string embedUrl, string? mirrorUrl, string pageUrl, CancellationToken ct)
    {
        try
        {
            if (!OnlineCinemaMethods.UseWebView2)
            {
                return null;
            }

            if (!_browser.IsInitialized)
            {
                await _browser.InitializeAsync();
            }

            var navUrl = embedUrl;
            var voice = string.Empty;
            var hash = embedUrl.IndexOf('#');
            if (hash > 0)
            {
                voice = Uri.UnescapeDataString(embedUrl[(hash + 1)..]);
                navUrl = embedUrl[..hash];
            }

            _browser.ClearPlaylistResponses();

            // Canary: if even a trivial site fails, the hidden browser's
            // networking is broken entirely — the log will say so before we
            // blame the target host
            var canary = await _browser.NavigateAsync("https://example.com/", ct);
            if (!canary)
            {
                _logger.LogInformation(
                    "Онлайн-кинотеатр: канарка WebView2 не открылась — сеть скрытого браузера недоступна.");
                return null;
            }

            // The stravers embed serves content only to iframe-like requests:
            // a top-level navigation (Sec-Fetch-Dest: document) gets a hard
            // network error even before headers matter. Via CDP the request
            // looks exactly like the kinobox iframe one — full partner Referer
            // and Sec-Fetch-Dest: iframe — and the page loads with its menu
            var referer = string.IsNullOrEmpty(mirrorUrl) ? "https://fixtyflux.cfd/" : mirrorUrl;
            await _browser.SetExtraHeadersAsync(new Dictionary<string, string>
            {
                ["Referer"] = referer,
                ["Sec-Fetch-Dest"] = "iframe",
                ["Sec-Fetch-Mode"] = "navigate",
                ["Sec-Fetch-Site"] = "cross-site",
                ["User-Agent"] = KinogoSite.UserAgent
            });

            var direct = await _browser.NavigateAsync(navUrl, ct);
            // Autoplay is blocked for the offscreen top-level page — start the
            // player first (muted play + center click), THEN poll for the
            // settings menu it builds once playback begins
            if (direct)
            {
                await _browser.RunScriptAsync(
                    "(function(){var v=document.querySelector('video');" +
                    "return v?(v.muted=true,v.play(),'played'):'no-video';})()", ct);
                await _browser.ClickAtAsync(1920, 1080);
            }

            var hasMenu = false;
            var bootDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < bootDeadline && !ct.IsCancellationRequested)
            {
                var probe = await _browser.RunScriptAsync(
                    "document.querySelectorAll('[data-allplay=\"settings\"]').length > 0 ? 'yes' : 'no'", ct);
                if (probe == "yes")
                {
                    hasMenu = true;
                    break;
                }

                var playState = await _browser.RunScriptAsync(
                    "(function(){var v=document.querySelector('video');" +
                    "return v?(v.muted=true,v.play(),'played'):'no-video';})()", ct);
                _logger.LogInformation("Онлайн-кинотеатр: alloha-старт: меню={Probe}, play={Play}.", probe, playState);
                await Task.Delay(1500, ct);
            }

            if (!hasMenu)
            {
                // what did the embed page actually render?
                var pageState = await _browser.RunScriptAsync(
                    "(function(){var t=document.title;var b=(document.body?document.body.innerText:'');" +
                    "return t + ' || ' + b.slice(0,200);})()", ct);
                _logger.LogInformation(
                    "Онлайн-кинотеатр: alloha-страница без меню — состояние: {State}.", pageState ?? "?");
            }

            if (hasMenu)
            {
                _logger.LogInformation("Онлайн-кинотеатр: alloha-плеер загружен напрямую (меню доступно).");
            }
            else if (!string.IsNullOrEmpty(mirrorUrl))
            {
                // The mirror page (kinokino.win → fixtyflux and alike) runs the
                // same player stack; the redirect chain often lands with
                // IsSuccess=false while the page is fully loaded — fine. Reset
                // the iframe-faking headers first: a forced Sec-Fetch-Dest on
                // the kinobox API XHR keeps the widget from mounting players
                await _browser.SetExtraHeadersAsync(new Dictionary<string, string>());
                await _browser.NavigateAsync(mirrorUrl, ct);
                var landed = await _browser.RunScriptAsync(
                    "location.href + ' | ' + document.title", ct);
                _logger.LogInformation(
                    "Онлайн-кинотеатр: alloha-страница (зеркало): {Landed}.", landed ?? "?");

                // the failed top-level attempt may have consumed the embed
                // tokens — ask the adapter API for a fresh alloha URL
                var playerUrl = navUrl;
                try
                {
                    var freshSite = OnlineCinemaSites.ByUrl(pageUrl);
                    if (freshSite != null)
                    {
                        var fresh = await freshSite.TryExtractEmbedUrlsAsync(pageUrl, ct);
                        if (fresh is { Count: > 0 })
                        {
                            playerUrl = fresh[0].Split('#')[0];
                        }
                    }
                }
                catch (Exception)
                {
                    // keep the original embed URL
                }

                await WakeMirrorPlayerAsync(playerUrl, ct);
            }

            // The mirror page chain is slow: kinobox JS → API → stravers
            // iframe → player. Autoplay is blocked off-screen — click the
            // player once the iframe mounts, muted, so playback starts and
            // the settings menu mounts with it
            var nudge2 = false;
            var playerReady = false;
            var waitDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
            while (DateTime.UtcNow < waitDeadline && !ct.IsCancellationRequested && !playerReady)
            {
                var probe = await _browser.RunScriptInAllFramesAsync(
                    "(function(){return (document.querySelectorAll('[data-allplay=\"settings\"]').length > 0) + ':' + " +
                    "(!!document.querySelector('video')) + ':' + document.querySelectorAll('iframe').length;})()", ct);
                playerReady = probe.Any(p => p.Contains(":true"));
                if (!playerReady)
                {
                    if (!nudge2)
                    {
                        nudge2 = true;
                        await _browser.RunScriptInAllFramesAsync(
                            "(function(){var v=document.querySelector('video');" +
                            "return v?(v.muted=true,v.play(),'played'):'no-video';})()", ct);
                        await _browser.ClickAtAsync(1920, 1080);
                    }

                    await Task.Delay(1500, ct);
                }
            }

            _logger.LogInformation(
                "Онлайн-кинотеатр: alloha-плеер {State} за {Seconds} с ожидания.",
                playerReady ? "появился" : "не появился", 25);

            var menuAttempts = 0;

            // Opens the allplay «Качество» pane and clicks the highest item —
            // every switch makes the player request a new signed master which
            // the interception below picks up. The menu lives in the stravers
            // iframe (cross-origin) — the script runs in every frame context.
            // The menu appears only after playback starts, so this is retried
            // from the interception loop
            async Task TryQualityMenuAsync(string stage)
            {
                menuAttempts++;
                var openState = await _browser.RunScriptInAllFramesAsync(
                    "(function(){var b=[...document.querySelectorAll('[data-allplay=\"settings\"]')]" +
                    ".find(x=>/Качество/.test(x.textContent));return b?(b.click(),'ok'):'no-btn';})()", ct);
                await Task.Delay(400, ct);
                var picked = await _browser.RunScriptInAllFramesAsync(
                    "(function(){var items=[...document.querySelectorAll('button,[role=menuitem],li')]" +
                    ".filter(x=>/^\\s*(2160|1440|1080|720|480|360)p\\s*$/i.test(x.textContent));" +
                    "if(!items.length)return 'no-items';" +
                    "items.sort(function(a,b){return parseInt(b.textContent,10)-parseInt(a.textContent,10);});" +
                    "items[0].click();return 'picked '+items[0].textContent.trim();})()", ct);
                _logger.LogInformation(
                    "Онлайн-кинотеатр: alloha-меню ({Stage}, попытка {Attempt}): открыто=[{Open}], качество=[{Picked}].",
                    stage, menuAttempts, string.Join("; ", openState), string.Join("; ", picked));
            }

            var nudgePlayed = false;
            // ABR climbs step-by-step (480 → 720 → … → 2160), each step is a
            // new signed master — give it time, but play on 1440p+ at once
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);

            // The SW serves one signed master PER QUALITY and the offscreen
            // player starts low (480p) upgrading as ABR warms up — collect the
            // hits for a while, keep the best resolution, play as soon as a
            // high one arrives. The signed URLs require the player's session
            // headers (Accepts-Controls + Authorizations) and the stravers
            // Origin/Referer — without them the CDN answers 403 instantly
            // (verified live) — every proxied request replays the captured set
            OnlineCinemaStream? best = null;
            var bestHeight = 0;
            OnlineCinemaBrowserService.StreamHit? lastHit = null;
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                var hit = await _browser.WaitForStreamHitAsync(TimeSpan.FromSeconds(6), ct);
                if (hit == null)
                {
                    // The player lives in the stravers iframe: video.play()
                    // must run inside that frame, plus a blind center click —
                    // the big play button sits in the viewport center
                    if (!nudgePlayed)
                    {
                        nudgePlayed = true;
                        await _browser.RunScriptInAllFramesAsync(
                            "(function(){var v=document.querySelector('video');" +
                            "return v?(v.muted=true,v.play(),'played'):'no-video';})()", ct);
                        await _browser.ClickAtAsync(1920, 1080);
                    }
                    else if (menuAttempts < 4)
                    {
                        // the allplay settings menu appears after playback
                        // starts — keep trying while waiting for hits
                        await TryQualityMenuAsync($"ожидание {menuAttempts}");
                    }

                    continue;
                }

                if (hit.Url.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                    !hit.Body.Contains("#EXTM3U", StringComparison.Ordinal))
                {
                    continue;
                }

                lastHit = hit;
                var height = 0;
                var rm = System.Text.RegularExpressions.Regex.Match(hit.Body, @"RESOLUTION=\d+x(\d+)");
                if (rm.Success && int.TryParse(rm.Groups[1].Value, out var h))
                {
                    height = h;
                }

                if (height <= bestHeight)
                {
                    continue;
                }

                bestHeight = height;

                // Replay the exact captured request headers through the proxy
                var proxyHeaders = new Dictionary<string, string>
                {
                    ["Origin"] = "https://theatre.stravers.live",
                    ["Referer"] = "https://theatre.stravers.live/",
                    ["User-Agent"] = KinogoSite.UserAgent
                };
                foreach (var captured in hit.Headers)
                {
                    proxyHeaders[captured.Key] = captured.Value;
                }

                var proxied = _proxy.WrapUrlWithHeaders(hit.Url, proxyHeaders);
                var stream = new OnlineCinemaStream { Url = proxied, Label = "поток" };
                if (hit.Body.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
                {
                    foreach (var kv in StreamService.ParseHlsMasterVariants(hit.Body, new Uri(hit.Url)))
                    {
                        // variants may live on other userplay subdomains —
                        // each host gets the same Origin/Referer registration
                        stream.Variants[kv.Key] = _proxy.WrapUrlWithHeaders(kv.Value, proxyHeaders);
                    }
                }

                // one rendition per Alloha file — the master itself is the
                // playable "Авто" entry
                stream.Variants["Авто"] = proxied;

                if (string.IsNullOrWhiteSpace(voice))
                {
                    voice = await _browser.RunScriptAsync(
                        "typeof fileList!=='undefined'&&fileList&&fileList.active?(fileList.active.translation||''):''", ct) ?? "";
                }

                stream.Playlist = new OnlineCinemaPlaylist
                {
                    Voiceovers =
                    [
                        new OnlineCinemaLeaf
                        {
                            Label = string.IsNullOrWhiteSpace(voice) ? "Alloha" : voice,
                            Origin = proxied,
                            ResolvedUrl = proxied
                        }
                    ]
                };
                best = stream;

                _logger.LogInformation(
                    "Онлайн-кинотеатр: alloha-поток перехвачен ({Height}p, вариантов: {Variants}) — {Hit}",
                    height, stream.Variants.Count, hit.Url.Length > 90 ? hit.Url[..90] : hit.Url);
                if (bestHeight < 1440 && menuAttempts < 3)
                {
                    // the player picked a low level — drive its menu up; the
                    // next signed master arrives as a fresh hit
                    await TryQualityMenuAsync($"апгрейд с {height}p");
                    continue;
                }

                if (bestHeight >= 1440)
                {
                    break; // 2K+ — play now
                }
            }

            if (best != null)
            {
                return best;
            }

            if (lastHit != null)
            {
                // only media playlists came through — one rendition, still playable
                var lastHeaders = new Dictionary<string, string>
                {
                    ["Origin"] = "https://theatre.stravers.live",
                    ["Referer"] = "https://theatre.stravers.live/",
                    ["User-Agent"] = KinogoSite.UserAgent
                };
                foreach (var captured in lastHit.Headers)
                {
                    lastHeaders[captured.Key] = captured.Value;
                }

                var proxied = _proxy.WrapUrlWithHeaders(lastHit.Url, lastHeaders);
                return new OnlineCinemaStream
                {
                    Url = proxied,
                    Label = "поток",
                    Variants = { ["Авто"] = proxied },
                    Playlist = new OnlineCinemaPlaylist
                    {
                        Voiceovers =
                        [
                            new OnlineCinemaLeaf
                            {
                                Label = string.IsNullOrWhiteSpace(voice) ? "Alloha" : voice,
                                Origin = proxied,
                                ResolvedUrl = proxied
                            }
                        ]
                    }
                };
            }

            _logger.LogInformation(
                "Онлайн-кинотеатр: alloha-поток не перехвачен за 35 с: {Url}", navUrl);
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: alloha-резолв через скрытый браузер не удался: {Url}", embedUrl);
            return null;
        }
    }

    // Mirror-page wake-up: the kinobox widget lazy-mounts its player on
    // visibility, so always scroll it into view and poke its buttons; if no
    // frame shows a video/menu after that, embed the alloha player directly
    // into the working mirror page — the embedder context the CDN accepts,
    // unlike the top-level navigation Edge blocks with ERR_BLOCKED_BY_CLIENT
    private async Task WakeMirrorPlayerAsync(string embedUrl, CancellationToken ct)
    {
        // scroll the player block into view + poke visible play buttons
        var state = await _browser.RunScriptAsync(
            "(function(){var b=document.querySelector('.kinobox__player,[class*=kinobox],[id*=kinobox]')||document.body;" +
            "b.scrollIntoView({block:'center'});" +
            "var btn=[...document.querySelectorAll('button,a')].find(x=>/^(смотреть|play|пуск)$/i.test((x.innerText||'').trim()));" +
            "if(btn)btn.click();" +
            "return 'iframes=' + document.querySelectorAll('iframe').length + ',btn=' + (btn?'yes':'no');})()", ct);
        _logger.LogInformation("Онлайн-кинотеатр: alloha-будильник зеркала: {State}.", state ?? "?");

        // wait for the widget's own player: video or allplay menu in any frame
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var sweep = await _browser.RunScriptInAllFramesAsync(
                "(function(){return (document.querySelector('video')?'v':'') + " +
                "(document.querySelector('[data-allplay=\"settings\"]')?'m':'');})()", ct);
            if (sweep.Count > 0)
            {
                _logger.LogInformation("Онлайн-кинотеатр: alloha-виджет ожил (кадры: {Frames}).",
                    string.Join("; ", sweep));
                return;
            }

            await Task.Delay(1500, ct);
        }

        var injected = await _browser.RunScriptAsync(
            "(function(){if(document.querySelector('video'))return 'has-video';" +
            "var f=document.createElement('iframe');" +
            "f.src=" + JsonSerializer.Serialize(embedUrl) + ";" +
            "f.allow='autoplay; fullscreen; encrypted-media';" +
            "f.style.cssText='position:fixed;inset:0;width:100vw;height:100vh;z-index:2147483647;background:#000;border:0';" +
            "document.body.appendChild(f);return 'injected';})()", ct);
        _logger.LogInformation(
            "Онлайн-кинотеатр: alloha-iframe на зеркале: {Result}.", injected ?? "?");
    }

    private async Task<OnlineCinemaStream?> TryResolveEmbedAsync(string embedUrl, string pageUrl, CancellationToken ct)
    {
        var embedHtml = await GetStringAsync(embedUrl, referer: pageUrl, iframe: true, ct);
        if (embedHtml == null)
        {
            _logger.LogInformation("Онлайн-кинотеатр: embed недоступен по HTTP: {Url}", embedUrl);
            return null;
        }

            _httpEmbedsOpened = true;

        // Veoveo: the balancer catalog answers the episode/voiceover tree with
        // pre-signed m3u8 links — plain HTTP, nothing to intercept
        if (VeoveoClient.IsVeoveoEmbedUrl(embedUrl))
        {
            return await TryResolveVeoveoHttpAsync(embedUrl, pageUrl, ct);
        }

        // Alloha: the embed's fileList carries every voiceover/season/episode
        // and the Borth-signed bnsi API issues per-quality masters — resolve
        // over HTTP. A failure here is a server-side rejection (nonce spend /
        // rate limit): the browser interception cannot help and only burns
        // 35 s before the next provider, so fall through at once
        if (StraversClient.IsAllohaEmbed(embedHtml))
        {
            var allohaHttp = await TryResolveAllohaHttpAsync(embedUrl, pageUrl, ct);
            if (allohaHttp != null)
            {
                return allohaHttp;
            }

            _logger.LogInformation(
                "Онлайн-кинотеатр: alloha HTTP-резолв не удался, перехожу к следующему провайдеру: {Url}", embedUrl);
            return null;
        }

        // allplay/stravers family: the whole video is locked inside the site's
        // own web player — mark the page so the UI can say "watch in browser"
        if (embedHtml.Contains("const fileList", StringComparison.Ordinal) &&
            embedHtml.Contains("const userParam", StringComparison.Ordinal))
        {
            _hadBrowserOnlyEmbed = true;

            // The signed userplay master IS playable outside the browser
            // (verified live) — the link itself is issued by the player's
            // service worker, so the hidden WebView2 loads the embed once and
            // the interception catches it (kinopoisk/kinobox 4K path). Some
            // embed hosts refuse top-level WebView2 navigation — the adapter
            // may point the browser at the full mirror page instead
            if (OnlineCinemaMethods.UseWebView2)
            {
                string? mirrorUrl = null;
                try
                {
                    var site = OnlineCinemaSites.ByUrl(pageUrl);
                    mirrorUrl = site == null
                        ? null
                        : await site.TryGetBrowserResolveUrlAsync(embedUrl, pageUrl, ct);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Онлайн-кинотеатр: browser-resolve URL не получен, открываю embed.");
                }

                var alloha = await ResolveAllohaViaBrowserAsync(embedUrl, mirrorUrl, pageUrl, ct);
                if (alloha != null)
                {
                    return alloha;
                }
            }
        }

        // cinemar click-gate (появился 2026-10): страница содержит один запакованный
        // eval, который строит форму «смотреть онлайн»; настоящий HTML плеера
        // отдаётся только на POST её вычисляемых полей. Сайт обязан сам исполнить
        // свой JS, поэтому гейт проходится в скрытом WebView2: клик по кнопке
        // запускает onsubmit (добавление полей) и форму, POST ведёт на страницу
        // плеера с тем же URL
        if (IsCinemarGate(embedHtml))
        {
            _logger.LogInformation("Онлайн-кинотеатр: cinemar клик-гейт, прохожу через скрытый браузер: {Url}", embedUrl);
            embedHtml = await SolveCinemarGateAsync(embedUrl, ct);
            if (embedHtml == null)
            {
                _logger.LogInformation("Онлайн-кинотеатр: клик-гейт не пройден: {Url}", embedUrl);
                return null;
            }
        }

        if (embedHtml.Contains("hls:", StringComparison.Ordinal))
        {
            _logger.LogInformation("Онлайн-кинотеатр: embed отдал конфиг с hls: {Url}", embedUrl);
        }

        // Series first: the config carries the full seasons/episodes tree
        // ("seasons":[...]) with a per-episode HLS link — no top-level `hls:`
        var seasonsJson = ExtractJsonArray(embedHtml, "seasons:[");
        if (seasonsJson != null)
        {
            var seriesStream = new OnlineCinemaStream { Label = "поток", IsPlainHls = true };
            if (BuildNextEmbedSeries(seasonsJson, seriesStream))
            {
                if (!await IsPlayableUrlAsync(seriesStream.Url, ct))
                {
                    _logger.LogInformation(
                        "Онлайн-кинотеатр: ссылка эпизода мертва, пробую следующий embed — {Url}", embedUrl);
                }
                else
                {
                    _logger.LogInformation(
                        "Онлайн-кинотеатр: поток получен из hls-конфига {Url} (сезонов: {Seasons}) — {Hit}",
                        embedUrl, seriesStream.Playlist?.Seasons?.Count ?? 0,
                        seriesStream.Url.Length > 100 ? seriesStream.Url[..100] : seriesStream.Url);
                    return seriesStream;
                }
            }
        }

        // Second provider family (nextembed-style): the player config carries
        // a plain master .m3u8 under `hls:` — no "#2" playlist, no voiceover
        // tree, quality variants come from the master itself
        var hlsMatch = System.Text.RegularExpressions.Regex.Match(
            embedHtml, @"hls:\s*""(?<url>[^""]+\.m3u8[^""]*)""");
        if (hlsMatch.Success)
        {
            var stream = new OnlineCinemaStream
            {
                Url = hlsMatch.Groups["url"].Value.Replace("\\/", "/"),
                Label = "поток"
            };

            // A dead master falls through to the next embed — the exception
            // must not abort the whole provider loop
            string master;
            try
            {
                master = await Http.GetStringAsync(stream.Url);
            }
            catch (Exception ex)
            {
                _logger.LogInformation(ex,
                    "Онлайн-кинотеатр: мастер недоступен, пробую следующий embed — {Url}", stream.Url);
                return null;
            }

            if (!master.Contains("#EXT-X-MEDIA"))
            {
                // Muxed variants — quality switching keeps working
                CopyVariants(await GetVariantsAsync(stream.Url), stream.Variants);
            }
            else
            {
                // Variants are video-only; audio rides in an EXT-X-MEDIA
                // group that only the master carries. Playing a variant
                // directly loses audio, so build one local mini-master per
                // quality (audio group + that single variant) — switching
                // quality plays the local file, ffmpeg pulls CDN playlists
                BuildAudioGroupMasters(master, new Uri(stream.Url), stream.Variants);

                // A multi-member group (rus/ukr) becomes voiceover leaves —
                // the picker switches audio, position preserved; labels come
                // from the embed config's audio.names (site player's menu)
                stream.Playlist = BuildAudioVoiceoverPlaylist(
                    master, new Uri(stream.Url), ExtractAudioNames(embedHtml));
            }
            _logger.LogInformation(
                "Онлайн-кинотеатр: поток получен из hls-конфига {Url} (аудио-группа: {Audio}, вариантов: {Variants}) — {Hit}",
                embedUrl, master.Contains("#EXT-X-MEDIA") ? "да" : "нет", stream.Variants.Count,
                stream.Url.Length > 100 ? stream.Url[..100] : stream.Url);
            return stream;
        }

        var fileMatch = System.Text.RegularExpressions.Regex.Match(
            embedHtml, @"""file"":""(#[^""]+)""");
        if (!fileMatch.Success)
        {
            _logger.LogInformation(
                "Онлайн-кинотеатр: в embed нет #2-плейлиста: {Url} — тело: {Body}",
                embedUrl, embedHtml.Length > 400 ? embedHtml[..400] : embedHtml);
            return null;
        }

        var nodes = CinemarDecoder.DecodePlaylist(fileMatch.Groups[1].Value);
        var isSeries = nodes.Any(n => n.Folder is { Count: > 0 });
        var origin = new Uri(embedUrl).GetLeftPart(System.UriPartial.Authority);

        if (!isSeries)
        {
            // Film: every voiceover is pre-resolved so switching is instant
            var leaves = CinemarDecoder.FlattenLeaves(nodes).Take(12).ToList();
            if (leaves.Count == 0)
            {
                return null;
            }

            var gate = new SemaphoreSlim(3, 3);
            var voiceovers = (await Task.WhenAll(leaves.Select(async leaf =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var (url, _) = await PostPlaylistLoadAsync(origin, leaf.Data, embedUrl, ct);
                    if (url == null)
                    {
                        return null;
                    }

                    var resolved = new OnlineCinemaLeaf
                    {
                        Label = CleanTrackLabel(leaf.Label),
                        Data = leaf.Data,
                        Origin = origin,
                        EmbedUrl = embedUrl,
                        ResolvedUrl = url
                    };
                    CopyVariants(await GetVariantsAsync(url), resolved.Variants);
                    return resolved;
                }
                finally
                {
                    gate.Release();
                }
            }))).Where(v => v != null).Cast<OnlineCinemaLeaf>().ToList();

            if (voiceovers.Count == 0)
            {
                return null;
            }

            if (!await IsPlayableUrlAsync(voiceovers[0].ResolvedUrl!, ct))
            {
                _logger.LogInformation(
                    "Онлайн-кинотеатр: ссылка озвучки мертва, пробую следующий embed — {Url}", embedUrl);
                return null;
            }

            var filmStream = new OnlineCinemaStream
            {
                Label = voiceovers[0].Label,
                Url = voiceovers[0].ResolvedUrl!,
                Playlist = new OnlineCinemaPlaylist { Voiceovers = voiceovers }
            };
            CopyVariants(voiceovers[0].Variants, filmStream.Variants);
            return filmStream;
        }

        // Series: seasons → episodes → voiceovers; leaves resolve lazily at
        // selection time (a series can carry dozens of them)
        var playlist = new OnlineCinemaPlaylist { Seasons = new List<OnlineCinemaSeason>() };
        foreach (var seasonNode in nodes)
        {
            var season = new OnlineCinemaSeason { Label = seasonNode.Title };
            foreach (var episodeNode in seasonNode.Folder ?? [])
            {
                var episode = new OnlineCinemaEpisode
                {
                    Label = string.IsNullOrWhiteSpace(episodeNode.Title2)
                        ? episodeNode.Title
                        : episodeNode.Title2
                };
                foreach (var voiceNode in episodeNode.Folder ?? [])
                {
                    if (string.IsNullOrWhiteSpace(voiceNode.Data))
                    {
                        continue;
                    }

                    episode.Voiceovers.Add(new OnlineCinemaLeaf
                    {
                        Label = CleanTrackLabel(voiceNode.Title),
                        Data = voiceNode.Data,
                        Origin = origin,
                        EmbedUrl = embedUrl
                    });
                }

                if (episode.Voiceovers.Count > 0)
                {
                    season.Episodes.Add(episode);
                }
            }

            if (season.Episodes.Count > 0)
            {
                playlist.Seasons.Add(season);
            }
        }

        if (playlist.Seasons.Count == 0)
        {
            return null;
        }

        // Default start: season 1, episode 1, first voiceover
        var defaultLeaf = playlist.Seasons[0].Episodes[0].Voiceovers[0];
        var defaultStream = await ResolveLeafAsync(defaultLeaf.Origin, defaultLeaf.Data, defaultLeaf.EmbedUrl, ct);
        if (defaultStream == null)
        {
            return null;
        }

        if (!await IsPlayableUrlAsync(defaultStream.Url, ct))
        {
            // The provider may hand out dead links (API 200, CDN 404) — fall
            // through to the next embed provider
            _logger.LogInformation(
                "Онлайн-кинотеатр: ссылка эпизода мертва, пробую следующий embed — {Url}", embedUrl);
            return null;
        }

        CopyVariants(defaultStream.Variants, defaultLeaf.Variants);
        defaultStream.Playlist = playlist;
        return defaultStream;
    }

    // Track titles carry flag <img> tags and entities from the embed markup —
    // strip them down to the plain voiceover name
    private static string CleanTrackLabel(string title)
    {
        var clean = System.Text.RegularExpressions.Regex.Replace(title ?? string.Empty, @"<[^>]*>", " ");
        clean = System.Net.WebUtility.HtmlDecode(clean);
        return System.Text.RegularExpressions.Regex.Replace(clean, @"\s+", " ").Trim();
    }

    private async Task<(string? File, string? DownloadToken)> PostPlaylistLoadAsync(
        string origin, string trackData, string embedUrl, CancellationToken ct)
    {
        try
        {
            var body = await PostApiAsync(origin, "/api/playlist/load", JsonSerializer.Serialize(trackData), embedUrl, ct);
            if (body == null)
            {
                return (null, null);
            }

            using var doc = JsonDocument.Parse(body);
            var file = doc.RootElement.TryGetProperty("file", out var f) ? f.GetString() : null;
            var download = doc.RootElement.TryGetProperty("download", out var d) ? d.GetString() : null;
            return (string.IsNullOrWhiteSpace(file) ? null : file,
                    string.IsNullOrWhiteSpace(download) ? null : download);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Онлайн-кинотеатр: POST api/playlist/load не удался.");
            return (null, null);
        }
    }

    // POST JSON to the player API: curl.exe first (its TLS passes the WAF),
    // HttpClient fallback; both methods disabled in settings -> null
    private async Task<string?> PostApiAsync(string origin, string apiPath, string jsonBody, string embedUrl,
        CancellationToken ct)
    {
        try
        {
            var api = origin + apiPath;
            if (OnlineCinemaMethods.UseCurl && await CurlHttp.GetAvailabilityAsync())
            {
                var posted = await CurlHttp.PostJsonAsync(api, jsonBody, embedUrl, origin, ct);
                if (posted is { Status: 200 })
                {
                    return posted!.Body;
                }

                _logger.LogInformation("Онлайн-кинотеатр: {Path} через curl ответил {Status}.",
                    apiPath, posted?.Status ?? 0);
                return null;
            }

            if (!OnlineCinemaMethods.UseHttpClient)
            {
                return null; // both HTTP methods disabled in settings
            }

            using var msg = new HttpRequestMessage(HttpMethod.Post, api)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            };
            msg.Headers.TryAddWithoutValidation("Referer", embedUrl);
            msg.Headers.TryAddWithoutValidation("Origin", origin);
            msg.Headers.TryAddWithoutValidation("User-Agent", KinogoSite.UserAgent);
            msg.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            using var resp = await Http.SendAsync(msg, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogInformation("Онлайн-кинотеатр: {Path} ответил {Status}.", apiPath, (int)resp.StatusCode);
                return null;
            }

            return body;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Онлайн-кинотеатр: POST {Path} не удался.", apiPath);
            return null;
        }
    }

    private static async Task<string?> GetStringAsync(string url, string referer, bool iframe, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        // curl.exe first — its TLS passes the WAF where .NET gets challenged
        if (OnlineCinemaMethods.UseCurl && await CurlHttp.GetAvailabilityAsync())
        {
            var result = await CurlHttp.GetAsync(url, referer, iframe, ct);
            if (result is { Status: 200 })
            {
                return result.Body;
            }

            return null;
        }

        if (!OnlineCinemaMethods.UseHttpClient)
        {
            return null; // both HTTP methods disabled in settings
        }

        using var msg = new HttpRequestMessage(HttpMethod.Get, url);
        if (iframe)
        {
            // The embed sits in an iframe — a cross-site subresource fetch
            msg.Headers.TryAddWithoutValidation("User-Agent", KinogoSite.UserAgent);
            msg.Headers.TryAddWithoutValidation("Referer", referer);
            msg.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "iframe");
            msg.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
            msg.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
        }
        else
        {
            KinogoSite.ApplyBrowserHeaders(msg);
        }

        using var resp = await Http.SendAsync(msg, ct);
        var html = await resp.Content.ReadAsStringAsync(ct);
        return resp.IsSuccessStatusCode ? html : null;
    }

    // Probes a resolved stream link before accepting it: providers can hand
    // out dead links (API 200, CDN 404 — the site player shows the same
    // "no video" error); a dead link must fall through to the next embed
    private static async Task<bool> IsPlayableUrlAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Fetches the master playlist and parses its renditions so the quality
    // picker has options; failure keeps the plain link (media playlist case)
    private static async Task<Dictionary<string, string>> GetVariantsAsync(string url)
    {
        var variants = new Dictionary<string, string>();
        try
        {
            var master = await Http.GetStringAsync(url);
            variants = StreamService.ParseHlsMasterVariants(master, new Uri(url));
            variants["Авто"] = url;
        }
        catch (Exception)
        {
            // Master fetch is best-effort — playback falls back to the plain link
        }

        return variants;
    }

    private static void CopyVariants(Dictionary<string, string> variants, Dictionary<string, string> target)
    {
        foreach (var kv in variants)
        {
            target[kv.Key] = kv.Value;
        }
    }

    // ---------- WebView2 fallback ----------

    private async Task<OnlineCinemaStream?> ResolveViaBrowserAsync(string pageUrl, CancellationToken ct)
    {
        if (!_browser.IsInitialized)
        {
            await _browser.InitializeAsync();
        }

        try
        {
            _browser.ClearPlaylistResponses();
            if (!await _browser.NavigateAsync(pageUrl, ct))
            {
                _logger.LogWarning(
                    "Онлайн-кинотеатр: страница фильма не открылась (или сайт требует проверку): {Url}", pageUrl);
                return null;
            }

            return await ResolveCoreAsync(pageUrl, ct);
        }
        finally
        {
            // The hidden browser is not needed once the stream link is known —
            // otherwise the site player keeps running in the background
            await _browser.ShutdownAsync();
        }
    }

    private async Task<OnlineCinemaStream?> ResolveCoreAsync(string pageUrl, CancellationToken ct)
    {
        // HTTP-opened embeds mean no WAF: the only realistic browser win is an
        // allplay hit — a 25 s budget, not the full minute of dead clicking
        var timeout = _httpEmbedsOpened ? TimeSpan.FromSeconds(25) : TotalTimeout;
        var deadline = DateTime.UtcNow + timeout;
        var clicked = 0;
        var lastSeenSrc = string.Empty;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            // Parser flow: wait for the embed iframe, then CDP-click it — the
            // site's own handler loads the player and fires the stream requests
            var candidates = await _browser.RunScriptJsonAsync(KinogoSite.IframeCandidatesJs, ct);
            if (candidates.ValueKind == JsonValueKind.Array)
            {
                foreach (var rect in candidates.EnumerateArray())
                {
                    if (rect.ValueKind != JsonValueKind.Object || !rect.TryGetProperty("x", out var cx))
                    {
                        continue;
                    }

                    var src = rect.TryGetProperty("src", out var s) ? s.GetString() ?? string.Empty : string.Empty;
                    // Series on nextembed: the seasons tree; films on cinemar: the
                    // full voiceover tree. The embed page itself stays reachable
                    // over plain HTTP even when the film page sits behind the WAF —
                    // the click flow would resolve only the translation the site
                    // player picked and the picker would collapse to one item
                    if (src.Contains("nextembed", StringComparison.OrdinalIgnoreCase) ||
                        src.Contains("cinemar", StringComparison.OrdinalIgnoreCase))
                    {
                        var embedUrl = src.StartsWith("//", StringComparison.Ordinal) ? "https:" + src : src;
                        var httpStream = await TryResolveEmbedAsync(embedUrl, pageUrl, ct);
                        if (httpStream?.Playlist is { } httpPlaylist &&
                            (httpPlaylist.Seasons is { Count: > 0 } ||
                             httpPlaylist.Voiceovers is { Count: > 0 }))
                        {
                            _logger.LogInformation(
                                "Онлайн-кинотеатр: дерево получено по HTTP из embed {Url} (сезонов: {Seasons}, озвучек: {Voiceovers}).",
                                embedUrl, httpPlaylist.Seasons?.Count ?? 0,
                                httpPlaylist.Voiceovers?.Count ?? 0);
                            return httpStream;
                        }
                    }

                    if (src != lastSeenSrc)
                    {
                        lastSeenSrc = src;
                        _logger.LogInformation(
                            "Онлайн-кинотеатр: клик по плееру {Src} ({W}x{H}).",
                            src,
                            rect.TryGetProperty("w", out var w) ? w.GetDouble() : 0,
                            rect.TryGetProperty("h", out var h) ? h.GetDouble() : 0);
                    }

                    await _browser.ClickAtAsync(cx.GetDouble(), rect.GetProperty("y").GetDouble());
                    clicked++;

                    var hit = await _browser.WaitForStreamHitAsync(ClickInterval, ct);
                    // P2P players (sevstar) fetch a .txt playlist the system
                    // player cannot open — wait for a direct .m3u8 hit instead
                    if (hit != null && hit.Url.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogInformation(
                            "Онлайн-кинотеатр: p2p-плейлист пропущен, жду прямую m3u8 — {Url}",
                            hit.Url.Length > 100 ? hit.Url[..100] : hit.Url);
                        continue;
                    }

                    // allplay/stravers: the CDN only serves the site's own web
                    // player — bail out at once, the "watch in browser" hint
                    // saves the full 60 s wait
                    if (hit != null && (hit.Url.Contains("/bnsi/", StringComparison.Ordinal) ||
                                        hit.Url.Contains("userplay.", StringComparison.OrdinalIgnoreCase) ||
                                        hit.Url.Contains("play-revers.", StringComparison.OrdinalIgnoreCase) ||
                                        hit.Url.Contains("reserve-stream.", StringComparison.OrdinalIgnoreCase)))
                    {
                        _logger.LogInformation(
                            "Онлайн-кинотеатр: allplay-плеер: видео доступно только в браузере, резолв остановлен.");
                        LastBrowserOnlyPageUrl = pageUrl;
                        return null;
                    }

                    if (hit != null && ExtractStream(hit) is { } resolved)
                    {
                        CopyVariants(await GetVariantsAsync(resolved.Url), resolved.Variants);
                        resolved.Playlist = new OnlineCinemaPlaylist
                        {
                            Voiceovers =
                            [
                                new OnlineCinemaLeaf
                                {
                                    Label = resolved.Label,
                                    Origin = resolved.Url,
                                    ResolvedUrl = resolved.Url
                                }
                            ]
                        };
                        resolved.Label = "поток";
                        _logger.LogInformation(
                            "Онлайн-кинотеатр: поток получен для {Url} (кликов: {Clicks}), вариантов {Variants}: {Hit}",
                            pageUrl, clicked, resolved.Variants.Count, hit.Url.Length > 100 ? hit.Url[..100] : hit.Url);
                        return resolved;
                    }
                }
            }
            else if (DateTime.UtcNow > deadline - TimeSpan.FromSeconds(15))
            {
                // No stream player on the page — maybe a YouTube trailer only
                var yt = await _browser.RunScriptAsync(KinogoSite.HasYouTubeOnlyJs, ct);
                if (!string.IsNullOrWhiteSpace(yt) && yt != "null")
                {
                    _logger.LogInformation("Онлайн-кинотеатр: на странице только YouTube-трейлер.");
                    return new OnlineCinemaStream { Label = "трейлер (YouTube)", Url = yt };
                }
            }
        }

        _logger.LogWarning(
            "Онлайн-кинотеатр: поток не получен за {Seconds} с: {Url} (кликов: {Clicks}).",
            timeout.TotalSeconds, pageUrl, clicked);
        return null;
    }

    // Provider-agnostic extraction: JSON {"file": ...} (string or array entries)
    // wins — it carries the master playlist (quality variants build from it);
    // otherwise the hit URL itself when the body is an m3u8 playlist
    private static OnlineCinemaStream? ExtractStream(OnlineCinemaBrowserService.StreamHit hit)
    {
        // allplay/stravers CDN serves video only to its own web player (a
        // TLS-fingerprint filter) — links captured from it are dead outside
        // the browser, so the page must fall through to the browser-only hint
        if (hit.Url.Contains("/bnsi/", StringComparison.Ordinal) || IsCdnMirrorUrl(hit.Url))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(hit.Body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in root.EnumerateArray())
                {
                    if (el.TryGetProperty("file", out var f) && f.GetString() is { Length: > 0 } file)
                    {
                        return new OnlineCinemaStream { Url = file };
                    }
                }
            }
            else if (root.TryGetProperty("file", out var fileEl) &&
                     fileEl.ValueKind == JsonValueKind.String &&
                     fileEl.GetString() is { Length: > 0 } single)
            {
                return new OnlineCinemaStream { Url = single };
            }
        }
        catch (JsonException)
        {
            // Not JSON — fall through to the m3u8 body check
        }

        if (hit.Body.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase))
        {
            return new OnlineCinemaStream { Url = hit.Url };
        }

        // The hit URL is a JSON/HTML wrapper (interkh p2p) — the playable
        // m3u8 link is inside the body, not the hit URL itself
        var body = hit.Body.Replace("\\/", "/");
        var abs = System.Text.RegularExpressions.Regex.Match(
            body, "https?://[^\"'\\s<>]+?\\.m3u8[^\"'\\s<>]*");
        if (abs.Success)
        {
            return new OnlineCinemaStream { Url = abs.Value };
        }

        if (hit.Body.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return new OnlineCinemaStream { Url = hit.Url };
        }

        return null;
    }

    private static bool IsCdnMirrorUrl(string url) =>
        url.Contains("userplay.", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("play-revers.", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("reserve-stream.", StringComparison.OrdinalIgnoreCase);
}
