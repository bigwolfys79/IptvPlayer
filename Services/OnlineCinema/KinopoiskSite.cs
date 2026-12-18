using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace IptvPlayer.Services;

// Site adapter for kinopoisk.ru: SSR Next.js list pages (no JS challenge body —
// one SSO-bypass cookie unlocks the session) + kinobox aggregator playback.
// The film pages carry no players; the kinobox API (flicksbar widget host)
// maps a kinopoisk id to embed providers, Collaps/embf resolves to .m3u8
// over plain HTTP
public static class KinopoiskSite
{
    public const string Id = "kinopoisk";
    public const string BaseUrl = "https://www.kinopoisk.ru";

    // Quick-search hits land in the catalog under this pseudo-category
    public const string SearchCategory = "поиск";

    // category name -> list path; ?page=N appended (&page=N on query paths)
    public static readonly IReadOnlyDictionary<string, string> Categories = new Dictionary<string, string>
    {
        ["все фильмы"] = "/lists/movies/",
        ["сериалы"] = "/lists/movies/?b=series",
        ["с высоким рейтингом"] = "/lists/movies/?b=high_rated",
        ["российские"] = "/lists/movies/?b=russian",
        ["зарубежные"] = "/lists/movies/?b=foreign",
        ["боевики"] = "/lists/movies/genre--action/",
        ["триллеры"] = "/lists/movies/genre--thriller/",
        ["комедии"] = "/lists/movies/genre--comedy/",
        ["драмы"] = "/lists/movies/genre--drama/",
        ["ужасы"] = "/lists/movies/genre--horror/",
        ["фэнтези"] = "/lists/movies/genre--fantasy/",
        ["приключения"] = "/lists/movies/genre--adventure/",
        ["аниме"] = "/lists/movies/genre--anime/",
        ["криминал"] = "/lists/movies/genre--crime/",
        ["семейные"] = "/lists/movies/genre--family/",
        ["мюзиклы"] = "/lists/movies/genre--musical/",
        ["вестерны"] = "/lists/movies/genre--western/",
        ["исторические"] = "/lists/movies/genre--history/",
        ["биографии"] = "/lists/movies/genre--biography/",
        ["спортивные"] = "/lists/movies/genre--sport/",
        ["документальные"] = "/lists/movies/genre--documentary/",
        ["музыкальные"] = "/lists/movies/genre--music/",
        ["короткометражки"] = "/lists/movies/genre--short/"
    };

    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36 Edg/158.0.0.0";

    public static string CategoryUrl(string category, int page)
    {
        var path = Categories.TryGetValue(category, out var p) ? p : "/lists/movies/";
        return page <= 1
            ? BaseUrl + path
            : $"{BaseUrl}{path}{(path.Contains('?') ? "&" : "?")}page={page}";
    }

    public static string YearUrl(int year, int page = 1) =>
        page <= 1
            ? $"{BaseUrl}/lists/movies/year--{year}/"
            : $"{BaseUrl}/lists/movies/year--{year}/?page={page}";

    // Whitelist genre -> list slug (only slugs the site actually serves;
    // мелодрама/детектив/военный/мультфильмы/детский/мистика/фантастика have
    // no working slug and stay local-only filters)
    public static readonly IReadOnlyDictionary<string, string> GenreSlugs = new Dictionary<string, string>
    {
        ["боевик"] = "action", ["триллер"] = "thriller", ["комедия"] = "comedy",
        ["драма"] = "drama", ["ужасы"] = "horror", ["фэнтези"] = "fantasy",
        ["приключения"] = "adventure", ["аниме"] = "anime", ["криминал"] = "crime",
        ["семейный"] = "family", ["мюзикл"] = "musical", ["вестерн"] = "western",
        ["исторические"] = "history", ["биография"] = "biography", ["спорт"] = "sport",
        ["документальные"] = "documentary", ["музыка"] = "music", ["короткометражка"] = "short"
    };

    // Filter-aware listing URL: /lists/movies/genre--X/year--Y/?b=…&page=N
    // (combinations verified live). The plain listings are the site's «Все»
    // catalog — kinobox providers cover it far beyond the «Онлайн» subset
    // (e.g. Silence of the Lambs plays while kinopoisk shows no online
    // marker). genre/group come from the VM combos ("series"/"films"/null);
    // the category's own genre slug and b-flag (b=high_rated etc.) apply
    // when no explicit filter overrides them
    public static string BuildCategoryUrl(string category, int page, string? genre, string? year, string? group)
    {
        string? genreSlug = null;
        if (!string.IsNullOrEmpty(genre) && GenreSlugs.TryGetValue(genre, out var slug))
        {
            genreSlug = slug;
        }
        else if (Categories.TryGetValue(category, out var catPath))
        {
            var gm = Regex.Match(catPath, @"genre--([a-z-]+)");
            if (gm.Success)
            {
                genreSlug = gm.Groups[1].Value;
            }
        }

        string? bFlag = null;
        if (group == "series")
        {
            bFlag = "b=series";
        }
        else if (group == "films")
        {
            bFlag = "b=films";
        }
        else if (Categories.TryGetValue(category, out var catPath2))
        {
            var bm = Regex.Match(catPath2, @"b=([a-z_]+)");
            if (bm.Success)
            {
                bFlag = "b=" + bm.Groups[1].Value;
            }
        }

        var path = "/lists/movies/";
        if (genreSlug != null)
        {
            path += $"genre--{genreSlug}/";
        }

        if (!string.IsNullOrEmpty(year) && year.All(char.IsDigit))
        {
            path += $"year--{year}/";
        }

        var query = new List<string>();
        if (bFlag != null)
        {
            query.Add(bFlag);
        }

        if (page > 1)
        {
            query.Add("page=" + page);
        }

        return query.Count > 0 ? BaseUrl + path + "?" + string.Join("&", query) : BaseUrl + path;
    }

    public static bool IsValidPageUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals("kinopoisk.ru", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("www.kinopoisk.ru", StringComparison.OrdinalIgnoreCase));

    // Yandex SSO push page (auto-submitting form) — the session itself needs
    // only the disable_server_sso_redirect cookie
    public static bool LooksLikeChallenge(string html) =>
        html.Contains("sso.passport.yandex.ru", StringComparison.OrdinalIgnoreCase) ||
        html.Contains("sso.kinopoisk.ru", StringComparison.OrdinalIgnoreCase);

    public static void ApplyBrowserHeaders(HttpRequestMessage msg)
    {
        msg.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        msg.Headers.TryAddWithoutValidation("Accept",
            "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        msg.Headers.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9");
        msg.Headers.TryAddWithoutValidation("Referer", BaseUrl + "/");
        msg.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");
        msg.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
        msg.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
        msg.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        // static SSO bypass — one cookie turns the anonymous tier into a
        // fully served session (verified live)
        msg.Headers.TryAddWithoutValidation("Cookie", "disable_server_sso_redirect=1");
    }

    public static void ApplyAjaxHeaders(HttpRequestMessage msg)
    {
        ApplyBrowserHeaders(msg);
        msg.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        msg.Headers.TryAddWithoutValidation("Origin", BaseUrl);
    }

    // Film id from a kinopoisk page URL (/film/1318972/, /series/1100777/)
    public static int? FilmIdFromUrl(string url)
    {
        var m = Regex.Match(url, @"^/(?:film|series)/(\d+)/");
        return m.Success && int.TryParse(m.Groups[1].Value, out var id) ? id : null;
    }

    // ---------- card parsing ----------

    // ---------- film page enrichment ----------

    // Parses the SSR film page: synopsis, year, genres, rating, og:image
    // poster. Cards carry none of these except year/rating fragments — the
    // fields fill in lazily when the film is opened
    public static (string Description, int Year, List<string> Genres, double Rating, string Poster) ParseFilmPage(
        string html)
    {
        html = SsrCommentRegex.Replace(html, " ");
        var description = Text(Regex.Match(html,
            @"synopsisSection__\w+.*?styles_paragraph__\w+""[^>]*>(.*?)</p>",
            RegexOptions.Singleline).Groups[1].Value);

        var yearMatch = Regex.Match(html, @"data-test-id=""year"".*?year--(\d{4})", RegexOptions.Singleline);
        var year = yearMatch.Success ? int.Parse(yearMatch.Groups[1].Value) : 0;

        var genres = new List<string>();
        var genreBlock = html.IndexOf(">Жанр</div>", StringComparison.Ordinal);
        if (genreBlock >= 0)
        {
            var window = html.Substring(genreBlock, Math.Min(1500, html.Length - genreBlock));
            foreach (Match slug in Regex.Matches(window, @"genre--([a-z-]+)/"))
            {
                if (GenreSlugs.FirstOrDefault(kv => kv.Value == slug.Groups[1].Value).Key is { Length: > 0 } name)
                {
                    genres.Add(name);
                }
            }
        }

        var ratingMatch = Regex.Match(html, @"Рейтинг Кинопоиска\s*([\d.]+)");
        double.TryParse(ratingMatch.Groups[1].Value.Replace(',', '.'),
            System.Globalization.CultureInfo.InvariantCulture, out var rating);

        // og:image on series pages is the wide banner; the film-poster img
        // carries the real vertical poster — prefer it, og:image as fallback
        var poster = Regex.Match(html,
            @"film-poster[^>]*?src=""(?://)?(?<p>[^""]+/(?<w>\d+)x(?<h>\d+))""",
            RegexOptions.Singleline);
        if (poster.Success && int.Parse(poster.Groups["h"].Value) > int.Parse(poster.Groups["w"].Value))
        {
            return (description, year, genres, rating, "https://" + poster.Groups["p"].Value);
        }

        poster = Regex.Match(html, @"property=""og:image""\s+content=""(?<p>https://[^""]+)""");
        return (description, year, genres, rating, poster.Groups["p"].Value);
    }

    // "1200x630" banner vs a "300x450" poster: a landscape size segment in
    // the URL marks the series og:image picked up by older builds
    internal static bool IsLandscapePoster(string url)
    {
        var m = Regex.Match(url, @"(\d+)x(\d+)$");
        return m.Success && int.Parse(m.Groups[1].Value) > int.Parse(m.Groups[2].Value);
    }

    // React SSR inserts <!-- --> separators between text nodes — they break
    // the [^<]+ field regexes (year ", <!-- -->2021" parses as ","); the
    // removal keeps text nodes readable, a space guards against gluing words
    private static readonly Regex SsrCommentRegex =
        new(@"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);

    // Parses the SSR list page: movie-list-item cards + pagination total
    public static (List<OnlineCinemaItem> Items, int TotalPages) ParseCategoryPageHtml(
        string html, string category)
    {
        html = SsrCommentRegex.Replace(html, " ");
        var items = new List<OnlineCinemaItem>();
        foreach (var card in html.Split("data-test-id=\"movie-list-item\"").Skip(1))
        {
            var item = ParseCard(card, category);
            if (item != null)
            {
                items.Add(item);
            }
        }

        return (items, ParseTotalPages(html));
    }

    private static OnlineCinemaItem? ParseCard(string card, string category)
    {
        var link = Regex.Match(card, @"href=""(/(?:film|series)/(\d+)/)""");
        if (!link.Success)
        {
            return null;
        }

        var item = new OnlineCinemaItem
        {
            PageUrl = BaseUrl + link.Groups[1].Value,
            Category = category
        };
        var img = Regex.Match(card, @"<img[^>]*alt=""([^""]*)""[^>]*src=""([^""]*)""[^>]*srcSet=""([^""]*)""");
        if (img.Success)
        {
            item.Title = Text(img.Groups[1].Value);
            item.PosterUrl = Poster(img.Groups[3].Value, img.Groups[2].Value);
        }

        if (item.Title.Length == 0)
        {
            item.Title = Text(Regex.Match(card, @"mainTitle[^>]*>([^<]+)").Groups[1].Value);
        }

        if (item.Title.Length == 0)
        {
            return null;
        }

        item.Year = ParseYear(Text(Regex.Match(card, @"secondaryText[^>]*>([^<]+)").Groups[1].Value));
        item.Rating = ParseRating(card);

        var infos = Regex.Matches(card, @"additionalInfo[^>]*><span[^>]*>(.*?)</span>", RegexOptions.Singleline)
            .Select(m => Text(m.Groups[1].Value))
            .Where(s => s.Length > 0)
            .ToList();
        if (infos.Count > 0)
        {
            item.Genres = ParseGenres(infos[0]);
        }

        return item;
    }

    // kinopoisk card genre forms → the m3u whitelist values
    private static readonly Dictionary<string, string> GenreAliases = new()
    {
        ["биографии"] = "биография",
        ["вестерны"] = "вестерн",
        ["военные"] = "военный",
        ["детские"] = "детский",
        ["детективы"] = "детектив",
        ["документальный"] = "документальные",
        ["короткометражки"] = "короткометражка",
        ["мюзиклы"] = "мюзикл",
        ["семейные"] = "семейный",
        ["спортивные"] = "спорт",
        ["история"] = "исторические"
    };

    // "Россия • драма  Режиссёр: Дмитрий Тюрин" → whitelisted genre names
    public static List<string> ParseGenres(string infoText)
    {
        var tail = string.Join("•", infoText.Split('•').Skip(1));
        var cut = tail.IndexOf("Режиссёр", StringComparison.Ordinal);
        if (cut >= 0)
        {
            tail = tail[..cut];
        }

        return tail.Split(',')
            .Select(s => Text(s).ToLowerInvariant())
            .Select(s => GenreAliases.TryGetValue(s, out var alias) ? alias : s)
            .Where(s => s.Length > 0 && M3UParserService.KnownGenres.Contains(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int ParseYear(string text)
    {
        var m = Regex.Match(text, @"(\d{4})");
        return m.Success ? int.Parse(m.Groups[1].Value) : 0;
    }

    private static double ParseRating(string card) =>
        double.TryParse(Regex.Match(card, @"kinopoiskValue[^>]*>([\d.]+)<").Groups[1].Value,
            System.Globalization.CultureInfo.InvariantCulture, out var r) ? r : 0;

    // srcSet carries 72x108 and 136x204 renditions — prefer the large one;
    // raw src values are protocol-relative ("//cdn...")
    private static string Poster(string srcSet, string src)
    {
        var large = srcSet.Split(", ")
            .Select(p => p.Split(' ')[0])
            .FirstOrDefault(u => u.Contains("136x204", StringComparison.Ordinal));
        var raw = large ?? src;
        if (raw.Length == 0)
        {
            return string.Empty;
        }

        return raw.StartsWith("//", StringComparison.Ordinal) ? "https:" + raw : raw;
    }

    private static string Text(string s) =>
        Regex.Replace(System.Net.WebUtility.HtmlDecode(Regex.Replace(s, "<[^>]+>", " ")), @"\s+", " ").Trim();

    // Pagination block links (styles_page__) give the real depth — the nav
    // carries the LAST page link («…» → 19502 on the base list), which is
    // the full «Все» catalog while the header counter shows only the online
    // subset (11885). The counter is the fallback when the nav is absent.
    // Nav hrefs carry HTML-escaped ampersands (&amp;page=)
    private static int ParseTotalPages(string html)
    {
        const int MaxPages = 25000;
        var total = 1;
        var decoded = html.Replace("&amp;", "&");
        foreach (Match m in Regex.Matches(decoded, @"styles_page__[^""]*""[^>]*href=""[^""]*[?&]page=(\d+)"))
        {
            if (int.TryParse(m.Groups[1].Value, out var page) && page > total && page <= MaxPages)
            {
                total = page;
            }
        }

        if (total > 1)
        {
            return total;
        }

        var counter = Regex.Match(
            decoded, @"styles_subtitle__\w+"">\s*([\d\u00a0\s]+?)\s*(?:фильмов|сериалов|мультфильмов)<");
        if (counter.Success)
        {
            var digits = new string(counter.Groups[1].Value.Where(char.IsDigit).ToArray());
            if (int.TryParse(digits, out var count) && count > 0)
            {
                var pages = Math.Min((count + 49) / 50, MaxPages);
                if (pages > total)
                {
                    total = pages;
                }
            }
        }

        return total;
    }

    // Runs in the page context (WebView2 fallback); mirrors ParseCategoryPageHtml
    public const string ParseCategoryPageJs = @"
(() => {
    const clean = s => (s || '').replace(/<[^>]+>/g, ' ').replace(/\s+/g, ' ').trim();
    const out = [];
    for (const el of document.querySelectorAll('[data-test-id=""movie-list-item""]')) {
        const a = el.querySelector('a[href^=""/film/""], a[href^=""/series/""]') ||
            el.querySelector('a[href*=""kinopoisk""]');
        const img = el.querySelector('img[alt]');
        const srcSet = (img && img.getAttribute('srcSet')) || '';
        const big = srcSet.split(', ').map(p => p.split(' ')[0]).find(u => u.includes('136x204')) ||
            (img && img.getAttribute('src')) || '';
        const src = big.startsWith('//') ? 'https:' + big : big;
        const yearText = clean(el.querySelector('[class*=""secondaryText""]')?.textContent);
        const infos = [...el.querySelectorAll('[class*=""additionalInfo""] span')].map(s => clean(s.textContent)).filter(Boolean);
        out.push({
            title: clean((img && img.alt) || (el.querySelector('[class*=""mainTitle""]')?.textContent)),
            url: a ? new URL(a.getAttribute('href'), location.origin).href : '',
            poster: src,
            year: (yearText.match(/(\d{4})/) || [0, 0])[1],
            genres: infos[0] || '',
            description: ''
        });
    }
    let total = 1;
    for (const a of document.querySelectorAll('[class*=""styles_page__""]')) {
        const m = (a.getAttribute('href') || '').match(/[?&]page=(\d+)/);
        if (m) total = Math.max(total, parseInt(m[1], 10));
    }
    const c = document.querySelector('[class*=""styles_subtitle__""]');
    if (c) {
        const m = clean(c.textContent).match(/([\d\s\u00a0]+)\s*(?:фильмов|сериалов|мультфильмов)/);
        if (m) {
            const n = parseInt(m[1].replace(/[\s\u00a0]/g, ''), 10);
            if (n > 0) total = Math.max(total, Math.min(Math.ceil(n / 50), 600));
        }
    }
    return { total: total, current: 1, items: out };
})()";

    public static OnlineCinemaItem? ToItem(JsonElement el, string category)
    {
        var title = el.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
        var url = el.TryGetProperty("url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
        if (title.Length == 0 || !IsValidPageUrl(url))
        {
            return null;
        }

        var genres = el.TryGetProperty("genres", out var g)
            ? ParseGenres(g.GetString() ?? string.Empty)
            : new List<string>();

        return new OnlineCinemaItem
        {
            PageUrl = url,
            Title = title,
            Year = el.TryGetProperty("year", out var y) &&
                   (y.ValueKind == JsonValueKind.Number ? y.TryGetInt32(out var n) : int.TryParse(y.GetString(), out n))
                ? n : 0,
            PosterUrl = el.TryGetProperty("poster", out var p) ? p.GetString() ?? string.Empty : string.Empty,
            Genres = genres,
            Description = el.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty,
            Category = category
        };
    }
}


// kinobox aggregator client: players for a kinopoisk id + title search.
// The widget on flicksbar mirrors (kinokino.win → fixtyflux.cfd and alike)
// calls {baseUrl}/api/players?kinopoisk={id}; api.kinobox.tv (the default
// host inside kinobox.js) drops non-browser TLS, the mirror base does not
public static class KinoboxClient
{
    private const string DefaultApiHost = "https://playcdnfb.top";
    private const string MirrorPageBase = "https://kinokino.win";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    // Re-discovered from the mirror page when the default host stops answering
    private static string _apiHost = DefaultApiHost;

    // Providers ranked by resolvability: Alloha resolves fully over HTTP
    // (fileList tree + Borth-signed bnsi per-quality masters up to 2160p,
    // every voiceover); Collaps serves plain-HTTP m3u8 with the audio group;
    // Veoveo answers the catalog-api episode tree; the browser interception
    // stays the fallback for alloha embeds the HTTP path fails on
    private static readonly string[] PlayerOrder = ["Alloha", "Collaps", "Veoveo", "Turbo"];

    // Embed player URLs for a kinopoisk film/series id; empty list = site
    // answered with no content, null = transport failed
    public static async Task<List<string>?> GetEmbedUrlsAsync(int kinopoiskId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var body = await FetchAsync($"{_apiHost}/api/players?kinopoisk={kinopoiskId}", ct);
            var embeds = body == null ? null : ParseEmbeds(body);
            if (embeds != null)
            {
                return embeds;
            }

            if (attempt == 0 && !await DiscoverApiHostAsync(kinopoiskId, ct))
            {
                return null;
            }
        }

        return null;
    }

    // Online search: the header suggest feed (graphql SuggestSearch, the
    // site's own query) → catalog cards with the kinopoisk ids; empty = no hits
    public static async Task<List<OnlineCinemaItem>?> SearchAsync(string query, CancellationToken ct)
    {
        var body = await FetchSuggestAsync(query, ct);
        var items = body == null ? null : ParseSuggest(body, query);
        if (items is { Count: > 0 })
        {
            return items;
        }

        // The feed answers null for many queries — the legacy full-search page covers them
        var legacy = await LegacySearchAsync(query, ct);
        return legacy ?? items;
    }

    // /s/type/film/list/1/find/<query>/ (SSR, windows-1251 under a utf-8
    // content type): the full phrase first, then its leading word filtered by
    // every query word
    private static async Task<List<OnlineCinemaItem>?> LegacySearchAsync(string query, CancellationToken ct)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var phrases = words.Length > 1 ? new[] { string.Join(' ', words), words[0] } : [query];
        var fetched = false;
        foreach (var phrase in phrases)
        {
            var html = await FetchLegacySearchAsync(phrase, ct);
            if (html == null)
            {
                continue;
            }

            fetched = true;
            var matched = ParseLegacySearch(html)
                .Where(i => words.All(w => i.Title.Contains(w, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (matched.Count > 0)
            {
                return matched;
            }
        }

        // null = both pages failed to load, the caller keeps its own answer
        return fetched ? [] : null;
    }

    private static async Task<string?> FetchLegacySearchAsync(string phrase, CancellationToken ct)
    {
        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Get,
                $"{KinopoiskSite.BaseUrl}/s/type/film/list/1/find/{Uri.EscapeDataString(phrase)}/");
            KinopoiskSite.ApplyBrowserHeaders(msg);
            using var resp = await Http.SendAsync(msg, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            // The page claims utf-8 but is served in windows-1251
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            try
            {
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(1251).GetString(bytes);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static readonly Regex LegacyElementRegex =
        new(@"<div class=""element"">(.*?)<div class=""clear"">", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex LegacyTitleRegex =
        new(@"<p class=""name""><a[^>]*href=""/((?:film|series)/\d+)/[^""]*""[^>]*>(.*?)</a>",
            RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex LegacyYearRegex = new(@"class=""year"">(\d{4})", RegexOptions.Compiled);

    private static readonly Regex LegacyRatingRegex =
        new(@"class=""rating[^""]*""[^>]*>\s*([\d.]+)\s*<", RegexOptions.Compiled);

    // "(сериал)" / "(мини-сериал)" suffix of the legacy result title
    private static readonly Regex LegacySerialSuffixRegex =
        new(@"\s*\((?:мини-)?сериал\)\s*$", RegexOptions.Compiled);

    // Result blocks of the legacy search page → catalog cards
    internal static List<OnlineCinemaItem> ParseLegacySearch(string html)
    {
        var items = new List<OnlineCinemaItem>();
        foreach (Match el in LegacyElementRegex.Matches(html))
        {
            var link = LegacyTitleRegex.Match(el.Groups[1].Value);
            if (!link.Success)
            {
                continue;
            }

            var title = LegacySerialSuffixRegex.Replace(HtmlDecode(link.Groups[2].Value), string.Empty).Trim();
            if (title.Length == 0)
            {
                continue;
            }

            var card = el.Groups[1].Value;
            var rating = LegacyRatingRegex.Match(card);
            items.Add(new OnlineCinemaItem
            {
                PageUrl = $"{KinopoiskSite.BaseUrl}/{link.Groups[1].Value}/",
                Title = title,
                Year = int.Parse(LegacyYearRegex.Match(card).Groups[1].Value),
                Rating = rating.Success &&
                         double.TryParse(rating.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var r)
                    ? r : 0,
                PosterUrl = $"https://st.kp.yandex.net/images/film_big/{KinopoiskSite.FilmIdFromUrl("/" + link.Groups[1].Value + "/")}.jpg",
                Genres = [],
                Category = KinopoiskSite.SearchCategory
            });
        }

        return items;
    }

    private static string HtmlDecode(string s) => Regex.Replace(System.Net.WebUtility.HtmlDecode(s), @"\s+", " ").Trim();

    // The endpoint whitelist accepts only the site's exact query text —
    // captured verbatim from the kinopoisk header suggest (formatting matters)
    private const string SuggestQuery =
        """
        query SuggestSearch($keyword: String!, $yandexCityId: Int, $limit: Int, $withUserData: Boolean!, $seasonSubscriptionsSupported: Boolean = false, $withMovieUpdatesReminder: Boolean!) {
          suggest(keyword: $keyword) {
            top(yandexCityId: $yandexCityId, limit: $limit) {
              topResult {
                global {
                  ...SuggestMovieItem
                  ...SuggestPersonItem
                  ...SuggestCinemaItem
                  ...SuggestMovieListItem
                  __typename
                }
                __typename
              }
              movies {
                movie {
                  ...SuggestMovieItem
                  __typename
                }
                __typename
              }
              persons {
                person {
                  ...SuggestPersonItem
                  __typename
                }
                __typename
              }
              cinemas {
                cinema {
                  ...SuggestCinemaItem
                  __typename
                }
                __typename
              }
              movieLists {
                movieList {
                  ...SuggestMovieListItem
                  __typename
                }
                __typename
              }
              __typename
            }
            __typename
          }
        }

        fragment ShortImage on Image {
          avatarsUrl
          fallbackUrl
          __typename
        }

        fragment MovieHdVerticalPoster on Movie {
          gallery {
            posters {
              hdVertical: vertical(override: OTT_WHEN_EXISTS) {
                ...ShortImage
                __typename
              }
              __typename
            }
            __typename
          }
          __typename
        }

        fragment MovieKpVerticalPoster on Movie {
          gallery {
            posters {
              kpVertical: vertical {
                ...ShortImage
                __typename
              }
              __typename
            }
            __typename
          }
          __typename
        }

        fragment TicketOption on Movie {
          ticketOption {
            purchasable
            releaseAnnounce {
              available
              releaseDate {
                accuracy
                date
                __typename
              }
              __typename
            }
            __typename
          }
          __typename
        }

        fragment SuggestMovieItem on Movie {
          id
          contentId
          title {
            russian
            original
            __typename
          }
          rating {
            kinopoisk {
              isActive
              value
              __typename
            }
            __typename
          }
          ...MovieHdVerticalPoster
          ...MovieKpVerticalPoster
          viewOption(context: {seasonSubscriptionsSupported: $seasonSubscriptionsSupported}) {
            buttonText
            isAvailableOnline: isWatchable(filter: {anyDevice: false, anyRegion: false})
            purchasabilityStatus
            contentPackageToBuy {
              billingFeatureName
              __typename
            }
            subscriptionBadge {
              image {
                avatarsUrl
                __typename
              }
              __typename
            }
            type
            availabilityAnnounce {
              groupPeriodType
              announcePromise
              availabilityDate
              type
              __typename
            }
            __typename
          }
          ...TicketOption
          userData @include(if: $withUserData) {
            isPlannedToWatch
            subscription @include(if: $withMovieUpdatesReminder) {
              isSubscribed
              __typename
            }
            __typename
          }
          ... on Film {
            productionYear
            __typename
          }
          ... on TvSeries {
            releaseYears {
              end
              start
              __typename
            }
            __typename
          }
          ... on TvShow {
            releaseYears {
              end
              start
              __typename
            }
            __typename
          }
          ... on MiniSeries {
            releaseYears {
              end
              start
              __typename
            }
            __typename
          }
          __typename
        }

        fragment SuggestPersonItem on Person {
          id
          name
          originalName
          birthDate
          poster {
            avatarsUrl
            fallbackUrl
            __typename
          }
          __typename
        }

        fragment SuggestCinemaItem on Cinema {
          id
          ctitle: title
          city {
            id
            name
            geoId
            __typename
          }
          __typename
        }

        fragment SuggestMovieListItem on MovieListMeta {
          id
          cover {
            avatarsUrl
            __typename
          }
          coverBackground {
            avatarsUrl
            __typename
          }
          name
          url
          description
          movies(limit: 0) {
            total
            __typename
          }
          __typename
        }
        """;

    private static async Task<string?> FetchSuggestAsync(string query, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            operationName = "SuggestSearch",
            variables = new
            {
                seasonSubscriptionsSupported = false,
                keyword = query,
                limit = 50,
                withUserData = false,
                withMovieUpdatesReminder = false
            },
            query = SuggestQuery
        });
        var headers = new Dictionary<string, string> { ["service-id"] = "25" };

        if (await CurlHttp.GetAvailabilityAsync())
        {
            var result = await CurlHttp.PostJsonAsync(
                "https://graphql.kinopoisk.ru/graphql/?operationName=SuggestSearch", payload,
                KinopoiskSite.BaseUrl + "/", KinopoiskSite.BaseUrl, ct, headers);
            if (result is { Status: 200 } && result.Body.Length > 0)
            {
                return result.Body;
            }
        }

        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Post,
                "https://graphql.kinopoisk.ru/graphql/?operationName=SuggestSearch")
            {
                Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
            };
            msg.Headers.TryAddWithoutValidation("User-Agent", KinopoiskSite.UserAgent);
            msg.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            msg.Headers.TryAddWithoutValidation("Referer", KinopoiskSite.BaseUrl + "/");
            msg.Headers.TryAddWithoutValidation("Origin", KinopoiskSite.BaseUrl);
            foreach (var (k, v) in headers)
            {
                msg.Headers.TryAddWithoutValidation(k, v);
            }

            using var resp = await Http.SendAsync(msg, ct);
            return resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(ct) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static List<OnlineCinemaItem>? ParseSuggest(string json) => ParseSuggest(json, null);

    // The site suggest is fuzzy (typo-tolerant, original-title matches): with
    // a query only cards whose russian/original title contains it are kept —
    // the site order is relevant enough to fall back on when nothing matches
    internal static List<OnlineCinemaItem>? ParseSuggest(string json, string? query)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("suggest", out var suggest) || suggest.ValueKind != JsonValueKind.Object ||
                !suggest.TryGetProperty("top", out var top) || top.ValueKind != JsonValueKind.Object)
            {
                return []; // the feed answers "top": null for many queries
            }

            var items = new List<OnlineCinemaItem>();
            var haystacks = new List<string>();
            var seen = new HashSet<int>();

            // "Возможно, вы искали" leads, then "Фильмы и сериалы"
            if (top.TryGetProperty("topResult", out var topResult) && topResult.ValueKind == JsonValueKind.Object &&
                topResult.TryGetProperty("global", out var global) && global.ValueKind == JsonValueKind.Object)
            {
                AddSuggestMovie(global, items, haystacks, seen);
            }

            if (top.TryGetProperty("movies", out var movies) && movies.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in movies.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("movie", out var movie))
                    {
                        AddSuggestMovie(movie, items, haystacks, seen);
                    }
                }
            }

            if (string.IsNullOrEmpty(query))
            {
                return items;
            }

            var matching = new List<OnlineCinemaItem>();
            for (var i = 0; i < items.Count; i++)
            {
                if (haystacks[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    matching.Add(items[i]);
                }
            }

            // Nothing matches literally (a typo) — the site's own order is
            // still the better answer than an empty list
            return matching.Count > 0 ? matching : items;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null; // an unexpected null node — the legacy search takes over
        }
    }

    private static void AddSuggestMovie(
        JsonElement movie, List<OnlineCinemaItem> items, List<string> haystacks, HashSet<int> seen)
    {
        if (movie.ValueKind != JsonValueKind.Object ||
            !movie.TryGetProperty("id", out var idEl) ||
            idEl.ValueKind != JsonValueKind.Number || !idEl.TryGetInt32(out var id) ||
            id <= 0 || !seen.Add(id) ||
            !movie.TryGetProperty("title", out var titles) || titles.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var russian = titles.TryGetProperty("russian", out var ru) && ru.ValueKind == JsonValueKind.String
            ? ru.GetString() ?? string.Empty
            : string.Empty;
        var original = titles.TryGetProperty("original", out var orig) && orig.ValueKind == JsonValueKind.String
            ? orig.GetString() ?? string.Empty
            : string.Empty;
        // Russian leads; the original doubles as a search haystack
        var title = russian.Length > 0 ? russian : original;
        if (title.Length == 0)
        {
            return;
        }

        var typeName = movie.TryGetProperty("__typename", out var tn) ? tn.GetString() ?? string.Empty : string.Empty;
        var isSerial = typeName is "TvSeries" or "TvShow" or "MiniSeries";
        // ids/years may be JSON null for unreleased titles — read defensively
        var year = 0;
        if (movie.TryGetProperty("productionYear", out var py) && py.ValueKind == JsonValueKind.Number &&
            py.TryGetInt32(out var y1))
        {
            year = y1;
        }
        else if (movie.TryGetProperty("releaseYears", out var ry) && ry.ValueKind == JsonValueKind.Object &&
                 ry.TryGetProperty("start", out var start) && start.ValueKind == JsonValueKind.Number &&
                 start.TryGetInt32(out var y2))
        {
            year = y2;
        }

        items.Add(new OnlineCinemaItem
        {
            PageUrl = $"{KinopoiskSite.BaseUrl}/{(isSerial ? "series" : "film")}/{id}/",
            Title = title,
            Year = year,
            Rating = movie.TryGetProperty("rating", out var rating) && rating.ValueKind == JsonValueKind.Object &&
                      rating.TryGetProperty("kinopoisk", out var kp) && kp.ValueKind == JsonValueKind.Object &&
                      kp.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetDouble()
                : 0,
            PosterUrl = SuggestPoster(movie),
            Genres = [],
            Category = KinopoiskSite.SearchCategory
        });
        haystacks.Add(russian + " " + original);
    }

    // Same card size as the list pages
    private const string SuggestPosterSize = "/136x204";
    private static readonly Regex PosterSizeRegex = new(@"/\d+x\d+$", RegexOptions.Compiled);

    private static string SuggestPoster(JsonElement movie)
    {
        if (!movie.TryGetProperty("gallery", out var gallery) || gallery.ValueKind != JsonValueKind.Object ||
            !gallery.TryGetProperty("posters", out var posters) || posters.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        foreach (var key in new[] { "kpVertical", "hdVertical" })
        {
            if (!posters.TryGetProperty(key, out var poster) || poster.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var field in new[] { "avatarsUrl", "fallbackUrl" })
            {
                if (poster.TryGetProperty(field, out var urlEl) && urlEl.ValueKind == JsonValueKind.String &&
                    urlEl.GetString() is { Length: > 0 } url)
                {
                    var absolute = url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;
                    // suggest avatars carry no size segment; the CDN 400s without one
                    return PosterSizeRegex.Replace(absolute, string.Empty) + SuggestPosterSize;
                }
            }
        }

        return string.Empty;
    }

    // {data:[{type, iframeUrl}]} → best-parseable provider first; entries
    // with an empty iframe mean "no such content" (kinobox answers every id)
    internal static List<string>? ParseEmbeds(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var entries = data.EnumerateArray()
                .Where(p => p.TryGetProperty("iframeUrl", out var u) && u.ValueKind == JsonValueKind.String)
                .Select(p => (
                    Type: p.TryGetProperty("type", out var t) ? t.GetString() ?? string.Empty : string.Empty,
                    Url: p.GetProperty("iframeUrl").GetString() ?? string.Empty))
                .Where(p => p.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                .ToList();
            return entries
                .OrderBy(e =>
                {
                    var idx = Array.FindIndex(PlayerOrder, t => e.Type.Equals(t, StringComparison.OrdinalIgnoreCase));
                    return idx >= 0 ? idx : PlayerOrder.Length;
                })
                .Select(e => e.Url)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // veoveo content metadata → catalog card (kinopoisk id → real page URL)
    public static OnlineCinemaItem? ParseVeoveoContent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var kpId = root.TryGetProperty("kinopoiskId", out var k) && k.ValueKind == JsonValueKind.Number
                ? k.GetInt32()
                : 0;
            if (kpId <= 0 || !root.TryGetProperty("title", out var titleEl) ||
                titleEl.GetString() is not { Length: > 0 } title)
            {
                return null;
            }

            var isSerial = root.TryGetProperty("contentType", out var ct2) &&
                           ct2.TryGetProperty("name", out var name) &&
                           (name.GetString() ?? string.Empty).Equals("Сериалы", StringComparison.OrdinalIgnoreCase);
            return new OnlineCinemaItem
            {
                PageUrl = $"{KinopoiskSite.BaseUrl}/{(isSerial ? "series" : "film")}/{kpId}/",
                Title = title,
                Year = root.TryGetProperty("year", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32() : 0,
                PosterUrl = root.TryGetProperty("posterUrl", out var p) ? p.GetString() ?? string.Empty : string.Empty,
                Genres = [],
                Description = root.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty,
                Category = KinopoiskSite.SearchCategory
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // curl.exe first (its TLS passes WAFs where .NET gets cut), HttpClient second
    private static async Task<string?> FetchAsync(string url, CancellationToken ct)
    {
        if (await CurlHttp.GetAvailabilityAsync())
        {
            var result = await CurlHttp.GetAsync(url, MirrorPageBase + "/", iframe: false, ct);
            if (result is { Status: 200 } && result.Body.Length > 0)
            {
                return result.Body;
            }
        }

        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Get, url);
            msg.Headers.TryAddWithoutValidation("User-Agent", KinopoiskSite.UserAgent);
            msg.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            msg.Headers.TryAddWithoutValidation("Referer", MirrorPageBase + "/");
            using var resp = await Http.SendAsync(msg, ct);
            return resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(ct) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // The mirror page inlines the kinobox baseUrl of the day
    // (kinobox('.kinobox', {baseUrl: 'https://...'})) — follow the redirect
    // chain and pick it up; false keeps the previous host
    private static async Task<bool> DiscoverApiHostAsync(int kinopoiskId, CancellationToken ct)
    {
        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Get,
                $"{MirrorPageBase}/film/{kinopoiskId}/");
            msg.Headers.TryAddWithoutValidation("User-Agent", KinopoiskSite.UserAgent);
            using var resp = await Http.SendAsync(msg, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return false;
            }

            var html = await resp.Content.ReadAsStringAsync(ct);
            var m = Regex.Match(html, @"baseUrl:\s*'(https://[^']+)'");
            if (!m.Success)
            {
                return false;
            }

            _apiHost = m.Groups[1].Value.TrimEnd('/');
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}


// Adapter over the static kinopoisk parser; the playlist URL
// (kinopoisk.ru / www.kinopoisk.ru) selects it through OnlineCinemaSites.ByUrl
public sealed class KinopoiskOnlineSite : IOnlineCinemaSite
{
    // The kinopoisk list pages are fetched through the site tiers directly
    private static bool _sessionValid;

    private static DateTime _sessionCheckedAt;

    public string Id => KinopoiskSite.Id;

    // v2: SSR-comment-stripped cards (year/genres/rating on every card) —
    // v1 rows lack the fields the filters sort by
    public int ParserVersion => 2;

    public string BaseUrl => KinopoiskSite.BaseUrl;

    public string DisplayName => L.T("OnlineCinema3_Name_Lbl");

    public bool SupportsSearch => true;

    public IReadOnlyDictionary<string, string> Categories => KinopoiskSite.Categories;

    public string CategoryUrl(string category, int page) => KinopoiskSite.CategoryUrl(category, page);

    public string YearUrl(int year, int page = 1) => KinopoiskSite.YearUrl(year, page);

    public bool HasYearListing => true;

    // DLE xsort POSTs do not apply — year goes through the year-- slug,
    // sorts are client-side on the site
    public bool SupportsSessionFilters => false;

    public string UserAgent => KinopoiskSite.UserAgent;

    public void ApplyBrowserHeaders(HttpRequestMessage msg) => KinopoiskSite.ApplyBrowserHeaders(msg);

    public void ApplyAjaxHeaders(HttpRequestMessage msg) => KinopoiskSite.ApplyAjaxHeaders(msg);

    public bool IsValidPageUrl(string url) => KinopoiskSite.IsValidPageUrl(url);

    public bool LooksLikeChallenge(string html) => KinopoiskSite.LooksLikeChallenge(html);

    public List<string> ExtractEmbedUrls(string filmHtml) => [];

    // Film pages carry no players — embeds come from the kinobox API keyed by
    // the id in the page URL; the resolver skips the film-page fetch when
    // this answers
    public async Task<List<string>?> TryExtractEmbedUrlsAsync(string pageUrl, CancellationToken ct)
    {
        var id = KinopoiskSite.FilmIdFromUrl(new Uri(pageUrl).AbsolutePath);
        return id == null ? null : await KinoboxClient.GetEmbedUrlsAsync(id.Value, ct);
    }

    // The first request of a session is 302-redirected to the Yandex SSO push
    // page; its Set-Cookie warms the curl jar — the retry answers 200 and the
    // jar keeps serving pages for about an hour
    public async Task<bool> EnsureSessionAsync(CancellationToken ct)
    {
        if (_sessionValid && DateTime.UtcNow - _sessionCheckedAt < TimeSpan.FromMinutes(30))
        {
            return true;
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await CurlHttp.GetAsync(BaseUrl + "/", BaseUrl + "/", iframe: false, ct);
            if (result is { Status: 200 } && !KinopoiskSite.LooksLikeChallenge(result.Body))
            {
                _sessionValid = true;
                _sessionCheckedAt = DateTime.UtcNow;
                return true;
            }
        }

        _sessionValid = false;
        return false;
    }

    public (List<OnlineCinemaItem> Items, int TotalPages) ParseCategoryPageHtml(
        string html, string category) => KinopoiskSite.ParseCategoryPageHtml(html, category);

    // Genre/year/group combos map onto list slugs server-side
    public string BuildCategoryUrl(string category, int page, string? genre, string? year, string? group) =>
        KinopoiskSite.BuildCategoryUrl(category, page, genre, year, group);

    // Fills description/year/genres/rating from the SSR film page — cards
    // carry almost none of these. Runs on playback start, updates the DB
    public async Task<bool> TryEnrichItemAsync(OnlineCinemaItem item, CancellationToken ct)
    {
        var landscapePoster = KinopoiskSite.IsLandscapePoster(item.PosterUrl);
        if (!KinopoiskSite.IsValidPageUrl(item.PageUrl) ||
            (item.Description.Length > 0 && item.Year > 0 && item.Genres.Count > 0 && item.Rating > 0 &&
             !landscapePoster))
        {
            return false; // already enriched / not a film page
        }

        if (!await EnsureSessionAsync(ct))
        {
            return false;
        }

        string? html = null;
        if (await CurlHttp.GetAvailabilityAsync())
        {
            var result = await CurlHttp.GetAsync(item.PageUrl, BaseUrl + "/", iframe: false, ct);
            if (result is { Status: 200 } && !KinopoiskSite.LooksLikeChallenge(result.Body))
            {
                html = result.Body;
            }
        }

        if (html == null)
        {
            try
            {
                using var msg = new HttpRequestMessage(HttpMethod.Get, item.PageUrl);
                KinopoiskSite.ApplyBrowserHeaders(msg);
                using var resp = await _http.SendAsync(msg, ct);
                html = resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(ct) : null;
            }
            catch (Exception)
            {
                html = null;
            }
        }

        if (html == null)
        {
            return false;
        }

        var (description, year, genres, rating, poster) = KinopoiskSite.ParseFilmPage(html);
        var changed = false;
        if (description.Length > 0 && item.Description.Length == 0)
        {
            item.Description = description;
            changed = true;
        }

        if (poster.Length > 0 && (item.PosterUrl.Length == 0 || KinopoiskSite.IsLandscapePoster(item.PosterUrl) && !KinopoiskSite.IsLandscapePoster(poster)))
        {
            item.PosterUrl = poster;
            changed = true;
        }

        if (year > 0 && item.Year == 0)
        {
            item.Year = year;
            changed = true;
        }

        if (genres.Count > 0 && item.Genres.Count == 0)
        {
            item.Genres = genres;
            changed = true;
        }

        if (rating > 0 && item.Rating == 0)
        {
            item.Rating = rating;
            changed = true;
        }

        return changed;
    }

    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public List<OnlineCinemaItem> ParseLightSearchHtml(string html, string category) => [];

    public string ParseCategoryPageJs => KinopoiskSite.ParseCategoryPageJs;

    public OnlineCinemaItem? ToItem(JsonElement el, string category) => KinopoiskSite.ToItem(el, category);

    public string SearchCategory => KinopoiskSite.SearchCategory;

    public string? LightSearchUrl => null;

    public string SearchPageUrl(string query) =>
        $"{KinopoiskSite.BaseUrl}/new-search/?text={Uri.EscapeDataString(query)}";

    public string? SearchRequestUrl(string query) => null;

    // Header suggest feed of kinopoisk itself: titles + ids + posters
    public async Task<List<OnlineCinemaItem>?> TrySearchAsync(string query, CancellationToken ct) =>
        await KinoboxClient.SearchAsync(query, ct);

    // The stravers embed refuses top-level WebView2 navigation (Unknown web
    // error) while the full kinobox mirror page plays the same film — the
    // hidden browser opens it and the interception catches the userplay master
    public Task<string?> TryGetBrowserResolveUrlAsync(string embedUrl, string pageUrl, CancellationToken ct)
    {
        var id = KinopoiskSite.FilmIdFromUrl(new Uri(pageUrl).AbsolutePath);
        return Task.FromResult<string?>(id == null ? null : $"https://kinokino.win/film/{id.Value}/");
    }
}
