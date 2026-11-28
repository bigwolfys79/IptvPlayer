using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace IptvPlayer.Services;

// Orchestrates catalog loading for the online cinema: first sync loads page 1 of
// every category, later opens refresh stale first pages in the background (new
// films appear on page 1), deeper pages load on demand as the user scrolls.
// Pages are fetched over plain HTTP (the site WAF passes in-site-looking
// requests — verified live); the hidden WebView2 is only a fallback.
// All methods must be called on the UI thread (WebView2 requirement).
public class OnlineCinemaCatalogService
{
    private const int Page1RefreshHours = 6;
    private const int PauseBetweenPagesMs = 2000;

    // Canonical all-films category name; site adapters key it the same way
    public const string AllFilmsCategory = "все фильмы";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private readonly ICatalogDatabaseService _db;
    private readonly OnlineCinemaBrowserService _browser;
    private readonly ILogger _logger;
    private readonly Random _random = new();

    // Active site adapter; set by the VM when a cinema playlist opens
    private IOnlineCinemaSite _site = OnlineCinemaSites.Default;

    public IOnlineCinemaSite Site
    {
        get => _site;
        set => _site = value ?? OnlineCinemaSites.Default;
    }

    public OnlineCinemaCatalogService(
        ICatalogDatabaseService db, OnlineCinemaBrowserService browser, ILogger<OnlineCinemaCatalogService> logger)
    {
        _db = db;
        _browser = browser;
        _logger = logger;
    }

    // Status text for the loading overlay / toast
    public event Action<string>? Progress;

    // A probed site profile was updated (search re-probe) — settings need saving
    public event Action? SettingsChanged;

    public static string YearCategoryKey(int year) => $"год {year}";

    private volatile bool _syncActive;

    // category -> desired (year, sort, genre, group); category -> filters
    // already applied to the site session in this run
    private readonly Dictionary<string, (string? Year, string? Sort, string? Genre, string? Group)> _desiredFilters =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string? Year, string? Sort, string? Genre, string? Group)> _appliedFilters =
        new(StringComparer.OrdinalIgnoreCase);

    // category -> xs_value (set by the UI when the user picks a sort order)
    private Dictionary<string, string> _sorts = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Sorts
    {
        get => _sorts;
        set => _sorts = new Dictionary<string, string>(value ?? [], StringComparer.OrdinalIgnoreCase);
    }

    // True while a background collection page is in flight — playlist refreshes
    // are skipped for its duration
    public bool IsSyncActive => _syncActive;

    private volatile bool _searchActive;

    private int _backgroundCursor;

    // Called from the playback timer (~every 2 minutes): deepens the "все фильмы"
    // category by one page — background collection never touches other
    // categories. Returns true when a page was loaded
    public async Task<bool> SyncNextBackgroundPageAsync(CancellationToken ct = default)
    {
        if (_syncActive)
        {
            return false;
        }

        _syncActive = true;
        try
        {
            if (!OnlineCinemaMethods.AnyHttp && !OnlineCinemaMethods.UseWebView2)
            {
                return false; // all parsing methods disabled in settings
            }

            var category = _site.Categories.Keys.First();
            var categoryPages = (await _db.GetLoadedPagesAsync(_site.Id))
                .Where(p => p.Category == category)
                .ToList();
            if (categoryPages.Count == 0)
            {
                return false; // not started — the first sync owns it
            }

            var next = categoryPages.Max(p => p.PageNumber) + 1;
            var total = categoryPages.Max(p => p.TotalPages);
            if (total > 0 && next > total)
            {
                return false; // exhausted
            }

            await LoadCategoryPageAsync(category, next, ct);
            _backgroundCursor = (_backgroundCursor + 1) % Math.Max(1, total);
            return true;
        }
        finally
        {
            _syncActive = false;
        }
    }

    // Pure-HTTP page fetch: null means "not usable" (challenge/403/empty/disabled
    // by settings) — the caller falls back to the hidden WebView2. curl.exe goes
    // DLE xsort: POST xsort=1&xs_field=defaultsort&xs_value=<value> to the
    // category URL sets the session sort and returns the sorted first page.
    // The session cookie jar must be reused by later page fetches. Saves the
    // sorted page as page 1 of the category
    // Session filters per category (DLE xsort): the site keeps the year
    // filter and sort order in its session — every page fetch of the
    // category returns filtered+sorted content until the session changes.
    // Genre/group ride the URL on session-less sites (kinopoisk slugs)
    public void SetCategoryFilter(string category, string? year, string? sort,
        string? genre = null, string? group = null)
    {
        _desiredFilters[category] = (year, sort, genre, group);
    }

    // Re-POSTs changed filters (year first, then sort — the last POST
    // response is the fully filtered+sorted page 1, reused by the caller)
    private async Task<string?> EnsureCategoryFiltersAsync(string category, CancellationToken ct)
    {
        if (!_desiredFilters.TryGetValue(category, out var desired))
        {
            return null;
        }

        // Aggregator sites have no PHP session: year/genre/group ride the
        // URL slug (LoadCategoryPageCoreAsync), the reset below still applies
        // so the saved page numbering follows the new filter
        if (!_site.SupportsSessionFilters)
        {
            var prev = _appliedFilters.TryGetValue(category, out var p0)
                ? p0 : (Year: (string?)null, Sort: (string?)null, Genre: (string?)null, Group: (string?)null);
            if (prev.Year != desired.Year || prev.Genre != desired.Genre || prev.Group != desired.Group)
            {
                await _db.ResetCategoryPagesAsync(_site.Id, category);
                _appliedFilters[category] = desired;
            }

            return null;
        }

        var applied = _appliedFilters.TryGetValue(category, out var a)
            ? a : (Year: (string?)null, Sort: (string?)null, Genre: (string?)null, Group: (string?)null);
        // Both sides empty — nothing to apply. A null->empty transition must
        // not POST or reset the saved page numbering
        if (string.IsNullOrEmpty(desired.Year) && string.IsNullOrEmpty(desired.Sort) &&
            string.IsNullOrEmpty(applied.Year) && string.IsNullOrEmpty(applied.Sort))
        {
            return null;
        }

        if (applied.Year == desired.Year && applied.Sort == desired.Sort)
        {
            return null;
        }

        var url = _site.CategoryUrl(category, 1);
        string? lastHtml = null;
        if (desired.Year != applied.Year)
        {
            var result = await CurlHttp.PostFormAsync(url,
                "xsort=1&xs_field=year&xs_value=" + Uri.EscapeDataString(desired.Year ?? ""),
                _site.BaseUrl + "/", _site.BaseUrl, ct);
            if (result is { Status: 200 } && !_site.LooksLikeChallenge(result.Body))
            {
                lastHtml = result.Body;
            }
        }

        if (desired.Sort != applied.Sort)
        {
            var result = await CurlHttp.PostFormAsync(url,
                "xsort=1&xs_field=defaultsort&xs_value=" + Uri.EscapeDataString(desired.Sort ?? ""),
                _site.BaseUrl + "/", _site.BaseUrl, ct);
            if (result is { Status: 200 } && !_site.LooksLikeChallenge(result.Body))
            {
                lastHtml = result.Body;
            }
        }

        // Applied state is cached only on full success — failures retry
        if (lastHtml != null)
        {
            _appliedFilters[category] = (desired.Year, desired.Sort, null, null);
            // The listing restarts at page 1 in the new order — drop the
            // stale page numbering, or "load more" would resume from pages
            // of the previous (unfiltered) order
            await _db.ResetCategoryPagesAsync(_site.Id, category);
        }

        return lastHtml;
    }

    // first (its TLS passes the WAF where .NET gets challenged), plain HttpClient
    // is the second tier, the hidden WebView2 the last one
    private async Task<(List<OnlineCinemaItem> Items, int TotalPages)?> TryLoadPageHttpAsync(
        string url, string category, CancellationToken ct)
    {
        if (!_site.IsValidPageUrl(url) || (!OnlineCinemaMethods.UseCurl && !OnlineCinemaMethods.UseHttpClient))
        {
            return null;
        }

        // SSO/challenge cookies (kinopoisk) — the plain tiers answer 302
        // without them
        if (!await _site.EnsureSessionAsync(ct))
        {
            return null;
        }

        // Year/sort filters live in the PHP session of the curl cookie jar —
        // the cookie-less HttpClient tier answers with the UNFILTERED listing,
        // so while filters are active only curl may fetch
        var filtersActive = _desiredFilters.TryGetValue(category, out var filter) &&
                            (!string.IsNullOrEmpty(filter.Year) || !string.IsNullOrEmpty(filter.Sort));

        foreach (var viaCurl in new[] { true, false })
        {
            if (viaCurl ? !OnlineCinemaMethods.UseCurl : (!OnlineCinemaMethods.UseHttpClient || filtersActive))
            {
                continue;
            }

            string? html;
            if (viaCurl)
            {
                if (!await CurlHttp.GetAvailabilityAsync())
                {
                    continue;
                }

                var result = await CurlHttp.GetAsync(url, _site.BaseUrl + "/", iframe: false, ct);
                html = result is { Status: 200 } ? result.Body : null;
            }
            else
            {
                try
                {
                    using var msg = new HttpRequestMessage(HttpMethod.Get, url);
                    _site.ApplyBrowserHeaders(msg);
                    using var resp = await Http.SendAsync(msg, ct);
                    html = resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(ct) : null;
                }
                catch (Exception)
                {
                    html = null;
                }
            }

            if (html == null || _site.LooksLikeChallenge(html))
            {
                continue;
            }

            var (items, total) = _site.ParseCategoryPageHtml(html, category);
            if (items.Count > 0)
            {
                return (items, total);
            }
        }

        return null;
    }

    // Info about the most recent SavePageAsync (valid under LoadGate) —
    // LoadNextPageAsync reports it to the UI
    private (string Category, int Page, int Total, int NewItems)? _lastSave;

    private async Task<List<OnlineCinemaItem>> SavePageAsync(
        string category, int page, List<OnlineCinemaItem> items, int total)
    {
        var existing = await _db.GetExistingPageUrlsAsync(_site.Id, items.Select(i => i.PageUrl));
        var newItems = items.Count(i => !existing.Contains(i.PageUrl));
        _lastSave = (category, page, total, newItems);
        if (page == 1)
        {
            // Stamp every tier: a browser-tier page-1 must also trip the
            // reload-loop guard below
            _lastPage1Fetch[category] = DateTime.UtcNow;
        }

        await _db.UpsertItemsAsync(_site.Id, items);
        await _db.SavePageInfoAsync(_site.Id, new OnlineCinemaPageInfo
        {
            Category = category,
            PageNumber = page,
            TotalPages = total
        });

        Progress?.Invoke($"{category}: страница {page}{(total > 0 ? $" из {total}" : "")} (+{newItems})");
        _logger.LogInformation("Онлайн-кинотеатр: {Category} стр. {Page} — {Count} карточек (+{New}), всего страниц {Total}.",
            category, page, items.Count, newItems, total);
        return items;
    }

    // Serializes catalog page fetches: parallel loads race the session cookie
    // jar and ping-pong the filter state (observed as alternating totals)
    private static readonly SemaphoreSlim LoadGate = new(1, 1);

    private readonly Dictionary<string, DateTime> _lastPage1Fetch = new(StringComparer.OrdinalIgnoreCase);

    public async Task<List<OnlineCinemaItem>> LoadCategoryPageAsync(string category, int page, CancellationToken ct = default)
    {
        await LoadGate.WaitAsync(ct);
        try
        {
            return await LoadCategoryPageCoreAsync(category, page, ct);
        }
        finally
        {
            LoadGate.Release();
        }
    }

    private async Task<List<OnlineCinemaItem>> LoadCategoryPageCoreAsync(string category, int page, CancellationToken ct)
    {
        var ensuredHtml = await EnsureCategoryFiltersAsync(category, ct);
        if (ensuredHtml != null && page == 1)
        {
            // The filter POST already returned the re-filtered page 1
            var (ensuredItems, ensuredTotal) = _site.ParseCategoryPageHtml(ensuredHtml, category);
            if (ensuredItems.Count > 0)
            {
                _lastPage1Fetch[category] = DateTime.UtcNow;
                return await SavePageAsync(category, 1, ensuredItems, ensuredTotal);
            }
        }

        string url;
        if (!_site.SupportsSessionFilters)
        {
            // Session-less sites: genre/year/group combos ride the URL
            var desired = _desiredFilters.TryGetValue(category, out var f)
                ? f : ((string? Year, string? Sort, string? Genre, string? Group))(null, null, null, null);
            url = _site.BuildCategoryUrl(category, page, desired.Genre, desired.Year, desired.Group);
        }
        else
        {
            url = _site.CategoryUrl(category, page);
            // Deep pages of the all-films listing take the year from the URL when
            // the site has a year listing: the session filter the page-1 POST
            // sets is not reliably carried by later GETs (observed as alternating
            // filtered/unfiltered totals)
            if (page > 1 &&
                category == AllFilmsCategory &&
                _site.HasYearListing &&
                _desiredFilters.TryGetValue(category, out var desired) &&
                !string.IsNullOrEmpty(desired.Year) &&
                int.TryParse(desired.Year, out var year))
            {
                url = _site.YearUrl(year, page);
            }
        }

        if (page == 1 && _lastPage1Fetch.TryGetValue(category, out var lastFetch) &&
            (DateTime.UtcNow - lastFetch).TotalSeconds < 10)
        {
            // Unchanged filters + fresh page 1: a fetch here is a reload loop,
            // not a user action — refuse it
            return new List<OnlineCinemaItem>();
        }

        var httpResult = await TryLoadPageHttpAsync(url, category, ct);
        if (httpResult != null)
        {
            if (page == 1)
            {
                _lastPage1Fetch[category] = DateTime.UtcNow;
            }

            return await SavePageAsync(category, page, httpResult.Value.Items, httpResult.Value.TotalPages);
        }

        if (!OnlineCinemaMethods.UseWebView2)
        {
            throw new InvalidOperationException("Скрытый браузер отключён в настройках онлайн-кинотеатра.");
        }

        if (!_browser.IsInitialized)
        {
            await _browser.InitializeAsync();
        }

        if (!await _browser.NavigateAsync(url, ct))
        {
            throw new InvalidOperationException($"Не удалось открыть страницу каталога: {url}");
        }

        var result = await _browser.RunScriptJsonAsync(_site.ParseCategoryPageJs, ct);
        var items = new List<OnlineCinemaItem>();
        if (result.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                var item = _site.ToItem(el, category);
                if (item != null)
                {
                    items.Add(item);
                }
            }
        }

        var total = result.TryGetProperty("total", out var t) && t.TryGetInt32(out var tp) ? tp : 0;
        return await SavePageAsync(category, page, items, total);
    }

    // Called when the source opens: page 1 of every category is (re)loaded when
    // missing or stale, everything else comes from the DB — instant open.
    // Skipped while a background collection page is in flight
    public async Task RefreshFirstPagesAsync(CancellationToken ct = default)
    {
        if (_syncActive)
        {
            return;
        }

        if (!_browser.IsInitialized)
        {
            await _browser.InitializeAsync();
        }

        var loaded = await _db.GetLoadedPagesAsync(_site.Id);
        var staleThreshold = DateTime.UtcNow.AddHours(-Page1RefreshHours);
        foreach (var category in _site.Categories.Keys)
        {
            ct.ThrowIfCancellationRequested();
            var page1 = loaded.FirstOrDefault(p => p.Category == category && p.PageNumber == 1);
            if (page1 != null && page1.LoadedAtUtc > staleThreshold)
            {
                continue;
            }

            try
            {
                await LoadCategoryPageAsync(category, 1, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Онлайн-кинотеатр: не удалось обновить «{Category}».", category);
            }

            await Task.Delay(JitteredPause(), ct);
        }
    }

    // Loads the next unloaded page of a category; when total is unknown keeps
    // going while the previous page returned cards. Null means "nothing was
    // fetched" (exhausted or unavailable)
    public async Task<OnlineCinemaPageLoadResult?> LoadNextPageAsync(string category, CancellationToken ct = default)
    {
        var pages = (await _db.GetLoadedPagesAsync(_site.Id))
            .Where(p => p.Category == category)
            .ToList();
        if (pages.Count == 0)
        {
            var first = await LoadCategoryPageAsync(category, 1, ct);
            var firstSave = _lastSave;
            return new OnlineCinemaPageLoadResult(
                first, category, 1, firstSave?.Total ?? 0, firstSave?.NewItems ?? first.Count);
        }

        var next = pages.Max(p => p.PageNumber) + 1;
        var total = pages.Max(p => p.TotalPages);
        if (total > 0 && next > total)
        {
            return null;
        }

        try
        {
            var items = await LoadCategoryPageAsync(category, next, ct);
            var save = _lastSave;
            return new OnlineCinemaPageLoadResult(
                items, category, next, total > 0 ? total : save?.Total ?? 0, save?.NewItems ?? items.Count);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: страница {Page} «{Category}» недоступна.", next, category);
            return null;
        }
    }

    // Site-side year listing: /xfsearch/god/<year>/ is fetched over plain HTTP
    // and stored under the "год N" pseudo-category. The site's first page
    // differs per year, so the year is re-requested rather than only filtered
    // locally. Browser fallback for when the WAF blocks plain HTTP
    private int JitteredPause() => PauseBetweenPagesMs + _random.Next(0, 1200);

    // Site quick search (DLE lightsearch): POST q=<query> returns JSON with an
    // HTML snippet of matches. Hits are stored in the catalog under the "поиск"
    // pseudo-category, so they join the local list and survive restarts.
    // Transport cascade is the same as for catalog pages: curl → HttpClient,
    // hidden WebView2 over the full /search/<query>/ page as the last resort.
    // Returns null when the search could not be performed, empty list when the
    // site answered with no matches
    public async Task<List<OnlineCinemaItem>?> SearchAsync(string query, CancellationToken ct = default)
    {
        query = query.Trim();
        if (query.Length < 2 || _searchActive)
        {
            return null;
        }

        // Sites without search (stale probed profile) get one re-probe chance;
        // still no search — the query is not supported
        if (!_site.SupportsSearch && !await TryReprobeSearchAsync())
        {
            return null;
        }

        _searchActive = true;
        try
        {
            List<OnlineCinemaItem>? items;
            var direct = await _site.TrySearchAsync(query, ct);
            if (direct != null)
            {
                // Online match plus everything the already-collected catalog
                // holds — local hits keep their original category so the
                // upsert below does not move them out of their listings
                var known = direct.Select(i => i.PageUrl)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var hit in await _db.SearchItemsAsync(_site.Id, query, 30))
                {
                    if (known.Add(hit.PageUrl))
                    {
                        direct.Add(hit);
                    }
                }

                items = direct;
            }
            else
            {
                items = await TrySearchHttpAsync(query, ct) ?? await SearchViaBrowserAsync(query, ct);
            }

            if (items is not { Count: > 0 })
            {
                return items;
            }

            await _db.UpsertItemsAsync(_site.Id, items);
            Progress?.Invoke($"Поиск «{query}»: найдено {items.Count}");
            _logger.LogInformation("Онлайн-кинотеатр: поиск по сайту «{Query}» — {Count} карточек сохранено в каталог.",
                query, items.Count);
            return items;
        }
        finally
        {
            _searchActive = false;
        }
    }

    // Older probed profiles may carry SearchKind "none" from a probe that
    // missed the search form (card templates without dle-content). Re-probes
    // the site once per session and swaps the adapter when search appeared
    private int _reprobeAttempted;

    private async Task<bool> TryReprobeSearchAsync()
    {
        if (_site is not GenericDleSite || _site.SupportsSearch ||
            Interlocked.Exchange(ref _reprobeAttempted, 1) == 1)
        {
            _logger.LogInformation(
                "Репробинг поиска пропущен: generic={Generic}, search={Search}, attempted={Attempted}.",
                _site is GenericDleSite, _site.SupportsSearch, _reprobeAttempted);
            return false;
        }

        _logger.LogInformation("Репробинг: пробую заново распознать поиск {Host}.", _site.BaseUrl);
        try
        {
            var profile = await OnlineCinemaSiteProbe.ProbeAsync(_site.BaseUrl, logger: _logger);
            if (profile == null || profile.SearchKind == "none")
            {
                return false;
            }

            var settings = SettingsService.Current;
            if (settings == null)
            {
                return false;
            }

            settings.OnlineCinemaSiteProfiles.RemoveAll(p => string.Equals(
                p.BaseUrl.TrimEnd('/'), profile.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            settings.OnlineCinemaSiteProfiles.Add(profile);
            OnlineCinemaSites.InvalidateGeneric(((GenericDleSite)_site).Host);
            _site = new GenericDleSite(profile);
            SettingsChanged?.Invoke();
            _logger.LogInformation(
                "Онлайн-кинотеатр: профиль {Host} обновлён — поиск {Search}.",
                profile.BaseUrl, profile.SearchKind);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: репробинг поиска {Host} не удался.", _site.BaseUrl);
            return false;
        }
    }

    // Fills the card fields the category page lacks (description/genres/
    // year/rating) from the film page — fired on playback start; the result
    // is persisted so the next list rebuild shows it
    public async Task<bool> EnrichItemAsync(OnlineCinemaItem item, CancellationToken ct = default)
    {
        try
        {
            if (!await _site.TryEnrichItemAsync(item, ct))
            {
                return false;
            }

            await _db.UpsertItemsAsync(_site.Id, [item]);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: обогащение карточки не удалось: {Url}", item.PageUrl);
            return false;
        }
    }

    // Non-null result means the HTTP tier answered (possibly with zero hits);
    // null means "unusable" — the caller falls back to the browser
    private async Task<List<OnlineCinemaItem>?> TrySearchHttpAsync(string query, CancellationToken ct)
    {
        if (!OnlineCinemaMethods.AnyHttp)
        {
            return null;
        }

        // Lightsearch AJAX sites (POST q=...) vs plain search-page sites (GET)
        var searchUrl = _site.LightSearchUrl ?? _site.SearchRequestUrl(query);
        if (searchUrl == null)
        {
            return null;
        }

        var isLightSearch = _site.LightSearchUrl != null;

        foreach (var viaCurl in new[] { true, false })
        {
            if (viaCurl ? !OnlineCinemaMethods.UseCurl : !OnlineCinemaMethods.UseHttpClient)
            {
                continue;
            }

            string? body;
            if (viaCurl)
            {
                if (!await CurlHttp.GetAvailabilityAsync())
                {
                    continue;
                }

                var result = isLightSearch
                    ? await CurlHttp.PostFormAsync(searchUrl, "q=" + Uri.EscapeDataString(query),
                        _site.BaseUrl + "/", _site.BaseUrl, ct)
                    : await CurlHttp.GetAsync(searchUrl, _site.BaseUrl + "/", iframe: false, ct);
                body = result is { Status: 200 } ? result.Body : null;
            }
            else
            {
                try
                {
                    using var msg = new HttpRequestMessage(
                        isLightSearch ? HttpMethod.Post : HttpMethod.Get, searchUrl);
                    if (isLightSearch)
                    {
                        _site.ApplyAjaxHeaders(msg);
                        msg.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["q"] = query });
                    }
                    else
                    {
                        _site.ApplyBrowserHeaders(msg);
                    }

                    using var resp = await Http.SendAsync(msg, ct);
                    body = resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(ct) : null;
                }
                catch (Exception)
                {
                    body = null;
                }
            }

            if (string.IsNullOrEmpty(body) || _site.LooksLikeChallenge(body))
            {
                continue;
            }

            var items = isLightSearch ? ParseSearchResponse(body) : null;
            if (items == null && !isLightSearch)
            {
                var (parsed, _) = _site.ParseCategoryPageHtml(body, _site.SearchCategory);
                items = parsed;
            }

            if (items != null)
            {
                return items;
            }
        }

        return null;
    }

    private List<OnlineCinemaItem>? ParseSearchResponse(string? json)
    {
        if (string.IsNullOrEmpty(json) || _site.LooksLikeChallenge(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var html = doc.RootElement.TryGetProperty("html", out var el) ? el.GetString() : null;
            return html == null ? null : _site.ParseLightSearchHtml(html, _site.SearchCategory);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<List<OnlineCinemaItem>?> SearchViaBrowserAsync(string query, CancellationToken ct)
    {
        if (_syncActive || !OnlineCinemaMethods.UseWebView2)
        {
            return null; // the hidden WebView2 may be busy / disabled in settings
        }

        try
        {
            if (!_browser.IsInitialized)
            {
                await _browser.InitializeAsync();
            }

            if (!await _browser.NavigateAsync(_site.SearchPageUrl(query), ct))
            {
                return null;
            }

            var result = await _browser.RunScriptJsonAsync(_site.ParseCategoryPageJs, ct);
            var items = new List<OnlineCinemaItem>();
            if (result.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var item = _site.ToItem(el, _site.SearchCategory);
                    if (item != null)
                    {
                        items.Add(item);
                    }
                }
            }

            return items;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: поиск через браузер «{Query}» не удался.", query);
            return null;
        }
    }
}
