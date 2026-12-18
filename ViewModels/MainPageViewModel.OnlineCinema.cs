using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using IptvPlayer.Models;
using IptvPlayer.Services;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;

namespace IptvPlayer.ViewModels;


public partial class MainPageViewModel
{
    private bool _isOnlineCinemaSource;
    private bool _isCinemaRefreshRunning;
    private bool _isLoadingMoreCinema;
    private bool _siteSearchRunning;
    private int? _lastSyncedYear;

    // Site quick-search results per query: hit page URLs stay visible in the
    // filtered list even when the query doesn't match the (Russian) title
    // text; the list keeps the site's suggest order — hits lead the filtered
    // view in that order
    private readonly Dictionary<string, List<string>> _siteSearchHits = new(StringComparer.OrdinalIgnoreCase);

    private readonly ICatalogDatabaseService _onlineCinemaDb;
    private readonly OnlineCinemaCatalogService _onlineCinemaCatalog;
    private readonly IOnlineCinemaStreamResolver _onlineCinemaResolver;


    public bool IsOnlineCinemaSource => _isOnlineCinemaSource;

    // Active cinema site adapter; switched when a cinema playlist opens
    public IOnlineCinemaSite CurrentSite => _onlineCinemaCatalog.Site;

    public void SetOnlineCinemaSite(string? playlistUrl)
    {
        _onlineCinemaCatalog.Site = OnlineCinemaSites.ByUrl(playlistUrl) ?? OnlineCinemaSites.Default;
        // Session-less sites sort the offline catalog — the combo offers only
        // the fields it holds
        OnlineCinemaSortOptions = CurrentSite.SupportsSessionFilters ? AllSiteSortOptions : LocalSortOptions;
    }

    // Legacy site profile (probed before a parser upgrade) — re-probes once,
    // swaps the adapter and drops the site's page markers so the next sync
    // upserts its rows with the new parser (genre/year fields, kinogo.mba case)
    public async Task EnsureSiteProfileUpToDateAsync()
    {
        // Builtin parser upgrades (kinopoisk v2: SSR comments broke year/
        // genres on v1 rows) — one page reset per version bump
        var site = _onlineCinemaCatalog.Site;
        var seen = AppSettings.OnlineCinemaSiteVersions.GetValueOrDefault(site.Id);
        if (seen < site.ParserVersion)
        {
            _logger.LogInformation(
                "Онлайн-кинотеатр: парсер {Site} обновился (v{Old} → v{New}) — каталог пересоберётся.",
                site.Id, seen, site.ParserVersion);
            await _onlineCinemaDb.ResetSitePagesAsync(site.Id);
            AppSettings.OnlineCinemaSiteVersions[site.Id] = site.ParserVersion;
            await _settingsService.SaveAsync(AppSettings);
        }

        if (_onlineCinemaCatalog.Site is not GenericDleSite generic ||
            generic.Profile.Version >= OnlineCinemaSiteProbe.CurrentProfileVersion)
        {
            return;
        }

        _logger.LogInformation(
            "Онлайн-кинотеатр: профиль {Host} устарел (v{Old} < v{New}) — перепробинг и пересборка каталога.",
            generic.Host, generic.Profile.Version, OnlineCinemaSiteProbe.CurrentProfileVersion);
        try
        {
            var profile = await OnlineCinemaSiteProbe.ProbeAsync(generic.BaseUrl);
            if (profile == null)
            {
                _logger.LogInformation(
                    "Онлайн-кинотеатр: перепробинг {Host} не удался — работаем со старым профилем.", generic.Host);
                return;
            }

            AppSettings.OnlineCinemaSiteProfiles.RemoveAll(p => string.Equals(
                p.BaseUrl.TrimEnd('/'), profile.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            AppSettings.OnlineCinemaSiteProfiles.Add(profile);
            OnlineCinemaSites.InvalidateGeneric(generic.Host);
            await _onlineCinemaDb.ResetSitePagesAsync(generic.Id);
            _onlineCinemaCatalog.Site = new GenericDleSite(profile);
            await _settingsService.SaveAsync(AppSettings);
            _logger.LogInformation(
                "Онлайн-кинотеатр: профиль {Host} обновлён до v{Version} — каталог будет пересобран.",
                profile.BaseUrl, profile.Version);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: миграция профиля {Host} не удалась.", generic.Host);
        }
    }


    public Visibility IsLoadMoreVisible => _isOnlineCinemaSource ? Visibility.Visible : Visibility.Collapsed;


    public Visibility IsLoadMoreBusyVisible => _isLoadingMoreCinema ? Visibility.Visible : Visibility.Collapsed;


    // Last "load more" outcome shown next to the button
    private string _loadMoreStatusText = string.Empty;

    public string LoadMoreStatusText
    {
        get => _loadMoreStatusText;
        set
        {
            _loadMoreStatusText = value;
            OnPropertyChanged(nameof(LoadMoreStatusText));
            OnPropertyChanged(nameof(IsLoadMoreStatusVisible));
        }
    }

    public Visibility IsLoadMoreStatusVisible =>
        string.IsNullOrEmpty(_loadMoreStatusText) ? Visibility.Collapsed : Visibility.Visible;


    public void SetOnlineCinemaSource(bool isOnlineCinema)
    {
        _isOnlineCinemaSource = isOnlineCinema;
        OnPropertyChanged(nameof(IsOnlineCinemaSource));
        OnPropertyChanged(nameof(IsOnlineCinemaSortVisible));
        OnPropertyChanged(nameof(IsLoadMoreVisible));
        OnPropertyChanged(nameof(IsLoadMoreBusyVisible));
        OnPropertyChanged(nameof(IsGroupFilterVisible));
    }


    // Coarse group for the category combo: series by their page path or by
    // the listing category (kinogo.is cards carry flat /id-slug.html URLs —
    // the path alone cannot tell a series; kinopoisk uses /series/{id}/),
    // everything else is a film
    internal static string GroupForItem(OnlineCinemaItem item) =>
        item.PageUrl.Contains("/serialy/", StringComparison.OrdinalIgnoreCase) ||
        item.PageUrl.Contains("/series/", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(item.Category, "сериалы", StringComparison.OrdinalIgnoreCase)
            ? L.T("OnlineCinema_Group_Serials")
            : L.T("OnlineCinema_Group_Films");

    internal static ChannelViewModel ItemToChannel(OnlineCinemaItem item) => new()
    {
        Name = item.Title,
        LogoUrl = item.PosterUrl,
        Group = GroupForItem(item),
        PageUrl = item.PageUrl,
        Description = item.Description,
        Year = item.Year,
        Genre = string.Join(",", item.Genres)
    };


    public async Task<List<ChannelViewModel>> LoadOnlineCinemaFromDbAsync()
    {
        var items = await _onlineCinemaDb.GetItemsAsync(CurrentSite.Id);
        return items.Select(ItemToChannel).ToList();
    }


    public async Task ReloadOnlineCinemaChannelsAsync()
    {
        // Playlist switched away — stale background work must not rebuild the list
        if (!_isOnlineCinemaSource)
        {
            return;
        }

        var items = await _onlineCinemaDb.GetItemsAsync(CurrentSite.Id);
        if (!CurrentSite.SupportsSessionFilters)
        {
            // Offline sort (kinopoisk) — applied on every rebuild so background
            // collection and load-more keep the chosen order
            items = ApplyLocalOnlineCinemaSort(items).ToList();
        }

        var channels = items.Select(ItemToChannel).ToList();
        var selected = SelectedChannel;
        var group = SelectedGroup;
        // The rebuild resets the combos via OnChannelsChanged → RefreshGroups();
        // the second RefreshGroups below restores the group only, so genre/year
        // are snapshotted and put back explicitly (a first-ever year sync used
        // to clear the year selection)
        var genre = SelectedGenre;
        var year = SelectedYear;

        // Suppress combo handlers while the rebuild resets them — restore
        // first, then filter once with the user's selections back in place
        _suppressFilterLoad = true;
        try
        {
            Channels = new ObservableCollection<ChannelViewModel>(channels);

            RefreshGroups(group, keepFilters: true);
            if (!string.IsNullOrEmpty(genre) && Genres.Contains(genre))
            {
                SelectedGenre = genre;
            }
            if (!string.IsNullOrEmpty(year) && Years.Contains(year))
            {
                SelectedYear = year;
            }
        }
        finally
        {
            _suppressFilterLoad = false;
        }

        // Re-filter with the restored selections (the OnChannelsChanged run
        // happened before they were put back)
        FilterChannels();
        RestoreOnlineCinemaSortSelection();
        if (selected != null)
        {
            var fresh = Channels.FirstOrDefault(
                c => !string.IsNullOrEmpty(c.PageUrl) && c.PageUrl == selected.PageUrl);
            if (fresh != null)
            {
                // The player keys its state by Id — a fresh instance must keep it
                fresh.Id = selected.Id;
                fresh.IsPlaying = selected.IsPlaying;
                SelectedChannel = fresh;
            }
        }
    }


    // First sync: one page per category with progress in the loading overlay
    public async Task<bool> InitialSyncOnlineCinemaAsync()
    {
        try
        {
            await _onlineCinemaCatalog.RefreshFirstPagesAsync();
            await ReloadOnlineCinemaChannelsAsync();
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Онлайн-кинотеатр: первичная синхронизация каталога не удалась.");
            return false;
        }
    }


    // Background collection (playback timer): deepens the catalog by one page
    // per tick; playlist refreshes are skipped while it runs
    public bool IsOnlineCinemaSyncActive => _onlineCinemaCatalog.IsSyncActive;

    // Visible list is re-read from the catalog DB at most once per the
    // configured interval while background collection runs
    private DateTime _lastCinemaListRefresh = DateTime.UtcNow;

    // Background collect/refresh run under this source; a playlist switch
    // cancels it so a finishing task cannot rebuild the other playlist's list
    private CancellationTokenSource _cinemaBackgroundCts = new();

    private CancellationToken BeginCinemaBackgroundWork()
    {
        if (_cinemaBackgroundCts.IsCancellationRequested)
        {
            _cinemaBackgroundCts.Dispose();
            _cinemaBackgroundCts = new CancellationTokenSource();
        }

        return _cinemaBackgroundCts.Token;
    }

    // Playlist switch: abort in-flight cinema work
    public void CancelOnlineCinemaBackgroundWork() => _cinemaBackgroundCts.Cancel();

    public async Task OnlineCinemaBackgroundCollectAsync()
    {
        if (_isCinemaRefreshRunning)
        {
            return;
        }

        var ct = BeginCinemaBackgroundWork();
        try
        {
            var loaded = await _onlineCinemaCatalog.SyncNextBackgroundPageAsync(ct);
            if (loaded && !ct.IsCancellationRequested)
            {
                var refreshMinutes = Math.Clamp(AppSettings.OnlineCinemaListRefreshMinutes, 0, 24 * 60);
                if (refreshMinutes == 0 ||
                    DateTime.UtcNow - _lastCinemaListRefresh < TimeSpan.FromMinutes(refreshMinutes))
                {
                    _logger.LogDebug("Онлайн-кинотеатр: страница каталога добавлена в БД, список не обновлялся.");
                    return;
                }

                _lastCinemaListRefresh = DateTime.UtcNow;
                await ReloadOnlineCinemaChannelsAsync();
                _logger.LogInformation("Онлайн-кинотеатр: фоновый сбор добавил страницу каталога, список обновлён.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Playlist switched mid-page — the DB keeps what was loaded
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: фоновый сбор страницы не удался.");
        }
    }


    // Background refresh on source open: page 1 of each stale category is
    // re-fetched so new films join the catalog without blocking the UI
    public async Task RefreshOnlineCinemaInBackgroundAsync()
    {
        if (_isCinemaRefreshRunning || _onlineCinemaCatalog.IsSyncActive)
        {
            return;
        }

        _isCinemaRefreshRunning = true;
        var ct = BeginCinemaBackgroundWork();
        try
        {
            await _onlineCinemaCatalog.RefreshFirstPagesAsync(ct);
            await ReloadOnlineCinemaChannelsAsync();
            _logger.LogInformation("Онлайн-кинотеатр: фоновое обновление первых страниц завершено.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Playlist switched mid-refresh — the DB keeps what was fetched
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: фоновое обновление не удалось.");
        }
        finally
        {
            _isCinemaRefreshRunning = false;
        }
    }


    // Loads the next page of the selected category (or any category with more
    // pages) and merges it into the channel list; the result is reported in
    // LoadMoreStatusText so the user sees what actually loaded
    [RelayCommand]
    public async Task LoadMoreOnlineCinemaAsync()
    {
        if (_isLoadingMoreCinema)
        {
            return;
        }

        _isLoadingMoreCinema = true;
        OnPropertyChanged(nameof(IsLoadMoreBusyVisible));
        try
        {
            // "Load more" follows the current category (see CurrentCinemaCategory):
            // series deepen their listing, films deepen the selected genre
            // (or "all films"); other groups still deepen the selected genre,
            // otherwise round-robin over site categories
            OnlineCinemaPageLoadResult? result = null;
            var category = CurrentCinemaCategory();

            if (category != null)
            {
                result = await _onlineCinemaCatalog.LoadNextPageAsync(category);
            }
            else
            {
                foreach (var cat in CurrentSite.Categories.Keys)
                {
                    category = cat;
                    result = await _onlineCinemaCatalog.LoadNextPageAsync(cat);
                    if (result is { Items.Count: > 0 })
                    {
                        break;
                    }
                }
            }

            if (result is { Items.Count: > 0 })
            {
                await ReloadOnlineCinemaChannelsAsync();
                var status = result.TotalPages > 0
                    ? string.Format(L.T("OnlineCinema_LoadMore_Status"),
                        result.Category, result.PageNumber, result.TotalPages)
                    : string.Format(L.T("OnlineCinema_LoadMore_StatusNoTotal"),
                        result.Category, result.PageNumber);
                status += " (" + (result.NewItems > 0
                    ? string.Format(L.T("OnlineCinema_LoadMore_NewCount"), result.NewItems)
                    : L.T("OnlineCinema_LoadMore_NoNew")) + ")";
                LoadMoreStatusText = status;
            }
            else
            {
                LoadMoreStatusText = string.Format(
                    L.T("OnlineCinema_LoadMore_Done"), category ?? "?");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: не удалось догрузить страницу каталога.");
            LoadMoreStatusText = L.T("OnlineCinema_LoadMore_Failed");
        }
        finally
        {
            _isLoadingMoreCinema = false;
            OnPropertyChanged(nameof(IsLoadMoreBusyVisible));
        }
    }


    // Site-side year sync: the first page differs per year, so when the user
    // picks a year the site is re-queried with its session year filter and the
    // fresh page lands in the catalog under a "год N" pseudo-category
    // Sort combo → DLE xsort POST for the category matching the current
    // group/genre; the sorted page 1 replaces the cached one and the list
    // reloads. Empty value resets to the site default.
    // Session-less sites (kinopoisk) have no server sort — the combo sorts
    // the offline catalog locally
    private bool _suppressOnlineCinemaSort;

    public async Task ApplyOnlineCinemaSortAsync(string sortValue)
    {
        if (_suppressOnlineCinemaSort || !_isOnlineCinemaSource)
        {
            return;
        }

        if (!CurrentSite.SupportsSessionFilters)
        {
            var localCategory = CurrentCinemaCategory() ?? OnlineCinemaCatalogService.AllFilmsCategory;
            if (string.IsNullOrEmpty(sortValue))
            {
                AppSettings.OnlineCinemaSorts.Remove(localCategory);
            }
            else
            {
                AppSettings.OnlineCinemaSorts[localCategory] = sortValue;
            }

            _ = _settingsService.SaveAsync(AppSettings);
            await ReloadOnlineCinemaChannelsAsync();
            return;
        }

        var category = CurrentCinemaCategory();
        if (category == null)
        {
            return;
        }

        if (string.IsNullOrEmpty(sortValue))
        {
            AppSettings.OnlineCinemaSorts.Remove(category);
        }
        else
        {
            AppSettings.OnlineCinemaSorts[category] = sortValue;
        }

        _ = _settingsService.SaveAsync(AppSettings);
        UpdateOnlineCinemaFilters(reloadCurrentPage: false);
        await ReloadCurrentCinemaCategoryAsync(category);
    }

    // Local ordering of the offline catalog by the stored card fields
    private IEnumerable<OnlineCinemaItem> ApplyLocalOnlineCinemaSort(List<OnlineCinemaItem> items)
    {
        var category = CurrentCinemaCategory() ?? OnlineCinemaCatalogService.AllFilmsCategory;
        var sort = AppSettings.OnlineCinemaSorts.GetValueOrDefault(category) ?? "";
        return sort switch
        {
            "rating" or "kp" => items.OrderByDescending(i => i.Rating).ThenByDescending(i => i.Year),
            "year" or "date" => items.OrderByDescending(i => i.Year).ThenByDescending(i => i.Rating),
            _ => items
        };
    }

    // Restores the combo from the stored sort for the current category
    // Push the persisted per-category sorts into the catalog service
    public void SyncCatalogSorts() => _onlineCinemaCatalog.Sorts = AppSettings.OnlineCinemaSorts;

    // The category matching the current group/genre selection (series →
    // "сериалы"; films → the selected genre or "все фильмы"; any other group
    // still deepens the selected genre when it is a site category); null
    // means the load-more round-robin over site categories
    private string? CurrentCinemaCategory()
    {
        if (SelectedGroup == L.T("OnlineCinema_Group_Serials"))
        {
            return "сериалы";
        }

        var genre = SelectedGenre;
        var genreCategory = !string.IsNullOrEmpty(genre) && genre != AllGenresOption &&
                            CurrentSite.Categories.ContainsKey(genre)
            ? genre
            : null;

        if (SelectedGroup == L.T("OnlineCinema_Group_Films"))
        {
            return genreCategory ?? OnlineCinemaCatalogService.AllFilmsCategory;
        }

        return genreCategory;
    }

    // Pushes the current year + per-category sorts into the catalog service
    public void UpdateOnlineCinemaFilters(bool reloadCurrentPage)
    {
        if (!_isOnlineCinemaSource)
        {
            return;
        }

        SyncCatalogSorts();
        var year = int.TryParse(SelectedYear, out var y) ? y.ToString() : "";
        // Genre/group ride the listing URL on session-less sites (kinopoisk
        // slugs); DLE sites keep them as local-only filters
        var genre = !string.IsNullOrEmpty(SelectedGenre) && SelectedGenre != AllGenresOption
            ? SelectedGenre
            : null;
        var group = SelectedGroup == L.T("OnlineCinema_Group_Serials")
            ? "series"
            : SelectedGroup == L.T("OnlineCinema_Group_Films") ? "films" : null;
        foreach (var cat in CurrentSite.Categories.Keys.Concat(new[] { "сериалы" }))
        {
            _onlineCinemaCatalog.SetCategoryFilter(cat, year,
                AppSettings.OnlineCinemaSorts.GetValueOrDefault(cat) ?? "", genre, group);
        }

        if (reloadCurrentPage)
        {
            var category = CurrentCinemaCategory();
            if (category != null)
            {
                _ = ReloadCurrentCinemaCategoryAsync(category);
            }
        }
    }

    private int _categoryReloadBusy;

    private async Task ReloadCurrentCinemaCategoryAsync(string category)
    {
        // Re-fetches page 1 with the session filters applied and refreshes the
        // list. Re-entrancy guard: the reload re-fires combo handlers, which
        // must not start another fetch cycle
        if (Interlocked.Exchange(ref _categoryReloadBusy, 1) == 1)
        {
            return;
        }

        try
        {
            try
            {
                await _onlineCinemaCatalog.LoadCategoryPageAsync(category, 1);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Онлайн-кинотеатр: не удалось обновить страницу «{Category}».", category);
            }

            await ReloadOnlineCinemaChannelsAsync();
        }
        finally
        {
            Interlocked.Exchange(ref _categoryReloadBusy, 0);
        }
    }

    // On open the sort combo starts at the site default ("По умолчанию");
    // per-category stored sorts only come back when the user picks a group
    public void ResetOnlineCinemaSortToDefault()
    {
        _suppressOnlineCinemaSort = true;
        SelectedOnlineCinemaSort = OnlineCinemaSortOptions[0];
        _suppressOnlineCinemaSort = false;
    }

    public void RestoreOnlineCinemaSortSelection()
    {
        var category = CurrentCinemaCategory();
        if (category == null)
        {
            return;
        }

        AppSettings.OnlineCinemaSorts.TryGetValue(category, out var stored);
        _suppressOnlineCinemaSort = true;
        SelectedOnlineCinemaSort = OnlineCinemaSortOptions.FirstOrDefault(o => o.Value == stored)
            ?? OnlineCinemaSortOptions[0];
        _suppressOnlineCinemaSort = false;
    }

    public void ApplyOnlineCinemaYear()
    {
        // List rebuilds reset the year combo to "all years" programmatically —
        // the transition null->empty must not reload the category (a reload
        // would POST empty filters and could drop the saved page numbering)
        var year = int.TryParse(SelectedYear, out var parsed) ? parsed : (int?)null;
        if (_lastSyncedYear == year)
        {
            return;
        }

        _lastSyncedYear = year;
        UpdateOnlineCinemaFilters(reloadCurrentPage: true);
    }

    // Film-page enrichment of the playing card: description/genres/year land
    // in the DB and the channel VM updates in place (UI-thread callback)
    private async Task EnrichOnlineCinemaChannelAsync(ChannelViewModel channel)
    {
        try
        {
            if (!_isOnlineCinemaSource || string.IsNullOrEmpty(channel.PageUrl))
            {
                return;
            }

            var item = new OnlineCinemaItem
            {
                PageUrl = channel.PageUrl,
                Title = channel.Name ?? string.Empty,
                Year = channel.Year,
                Description = channel.Description ?? string.Empty,
                Genres = string.IsNullOrEmpty(channel.Genre)
                    ? new List<string>()
                    : channel.Genre.Split(',').Select(g => g.Trim()).Where(g => g.Length > 0).ToList()
            };
            if (!await _onlineCinemaCatalog.EnrichItemAsync(item))
            {
                return;
            }

            if (!string.IsNullOrEmpty(item.Description) && string.IsNullOrEmpty(channel.Description))
            {
                channel.Description = item.Description;
            }

            if (item.Year > 0 && channel.Year == 0)
            {
                channel.Year = item.Year;
            }

            if (item.Genres.Count > 0 && string.IsNullOrEmpty(channel.Genre))
            {
                channel.Genre = string.Join(",", item.Genres);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Онлайн-кинотеатр: обогащение карточки «{Name}» не удалось.", channel.Name);
        }
    }

    // Online cinema site search: runs for every query (next to the local
    // filter), hits are saved to the catalog (pseudo-category "поиск") and
    // remembered per query so the filtered list keeps showing them
    public async Task<bool> SearchOnlineCinemaSiteAsync(string query, CancellationToken ct = default)
    {
        query = query.Trim();
        if (!_isOnlineCinemaSource || query.Length < 2 || _siteSearchRunning)
        {
            return false;
        }

        _siteSearchRunning = true;
        try
        {
            var items = await _onlineCinemaCatalog.SearchAsync(query, ct);
            if (items == null)
            {
                _logger.LogInformation(
                    "Поиск по сайту «{Query}»: поиск недоступен (адаптер {Site}, поиск {Search}).",
                    query, _onlineCinemaCatalog.Site.Id, _onlineCinemaCatalog.Site.SupportsSearch);
                return false; // transport failed — leave the query retryable
            }

            _siteSearchHits[query] = items.Select(i => i.PageUrl).ToList();
            if (items.Count > 0)
            {
                await ReloadOnlineCinemaChannelsAsync();
            }

            _logger.LogInformation("Онлайн-кинотеатр: поиск по сайту «{Query}» — {Count} результатов.",
                query, items.Count);
            return items.Count > 0;
        }
        catch (OperationCanceledException)
        {
            // Query changed mid-search — the fresh query re-triggers on debounce
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: поиск по сайту «{Query}» не удался.", query);
            return false;
        }
        finally
        {
            _siteSearchRunning = false;
        }
    }
}
