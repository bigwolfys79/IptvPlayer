using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using IptvPlayer.Models;
using IptvPlayer.Services;
using Microsoft.Extensions.Logging;
using Windows.Media.Playback;

namespace IptvPlayer.ViewModels;


public partial class PlayerViewModel : ObservableObject
{
    private readonly IStreamService _streamService;
    private readonly ISettingsService _settingsService;
    private readonly ILogger<PlayerViewModel> _logger;
    private readonly Services.OnlineCinemaDownloadManager _downloadManager;

    private string _streamId = string.Empty;
    private string? _lastStreamUrl;

    public string StreamId
    {
        get => _streamId;
        set => SetProperty(ref _streamId, value);
    }

    private string _currentPosition = "00:00:00";

    public string CurrentPosition
    {
        get => _currentPosition;
        set => SetProperty(ref _currentPosition, value);
    }

    private MediaPlayer? _player;

    public MediaPlayer? Player
    {
        get => _player;
        set => SetProperty(ref _player, value);
    }

    private bool _isBuffering;

    public bool IsBuffering
    {
        get => _isBuffering;
        set => SetProperty(ref _isBuffering, value);
    }

    private string? _streamError;

    public string? StreamError
    {
        get => _streamError;
        set => SetProperty(ref _streamError, value);
    }

    public int? CurrentPlayerChannelId { get; private set; }

    public bool IsArchivePlaying { get; private set; }


    public bool IsVodPlaying { get; private set; }

    private ChannelViewModel? _vodChannel;
    private ChannelViewModel? _liveChannel;
    private Dictionary<string, string> _vodVariantUrls = new();


    public IReadOnlyList<string> VodQualities { get; private set; } = Array.Empty<string>();


    public string? CurrentVodQuality { get; private set; }

    private List<PortalEpisode> _vodEpisodes = new();


    public IReadOnlyList<PortalEpisode> VodEpisodes { get; private set; } = Array.Empty<PortalEpisode>();


    public int CurrentVodEpisodeIndex { get; private set; } = -1;


    public ChannelViewModel? VodChannel => _vodChannel;


    // Online cinema: season/episode/voiceover tree for the picker combos
    public Services.OnlineCinemaPlaylist? OnlineCinemaPlaylist { get; private set; }

    public int OcSeasonIndex { get; private set; } = -1;

    public int OcEpisodeIndex { get; private set; } = -1;

    public int OcVoiceoverIndex { get; private set; } = -1;

    private Services.IOnlineCinemaStreamResolver _onlineCinemaResolver;

    // Switches season/episode/voiceover (-1 = keep the current one) and plays
    // the leaf: lazy api resolution, quality = PreferredQuality cap, position
    // preserved when only the voiceover changes
    // One leaf switch at a time: every switch costs a fresh bnsi and a
    // player restart — a click during the running one is dropped
    public async Task<bool> PlayOnlineCinemaLeafAsync(int seasonIndex, int episodeIndex, int voiceoverIndex)
    {
        if (_leafSwitchRunning)
        {
            _logger.LogInformation("Онлайн-кинотеатр: переключение листа уже идёт — клик пропущен.");
            return false;
        }

        _leafSwitchRunning = true;
        try
        {
            return await PlayOnlineCinemaLeafCoreAsync(seasonIndex, episodeIndex, voiceoverIndex);
        }
        finally
        {
            _leafSwitchRunning = false;
        }
    }

    // true = the new leaf was handed to the player
    private async Task<bool> PlayOnlineCinemaLeafCoreAsync(int seasonIndex, int episodeIndex, int voiceoverIndex)
    {
        var playlist = OnlineCinemaPlaylist;
        if (playlist == null || _vodChannel == null || !IsVodPlaying)
        {
            return false;
        }

        // An explicit season switch starts from that season's first episode;
        // -1 keeps the current episode for episode/voiceover-only switches
        if (seasonIndex >= 0 && seasonIndex != OcSeasonIndex)
        {
            episodeIndex = 0;
        }
        seasonIndex = seasonIndex < 0 ? OcSeasonIndex : seasonIndex;
        episodeIndex = episodeIndex < 0 ? OcEpisodeIndex : episodeIndex;
        voiceoverIndex = voiceoverIndex < 0 ? OcVoiceoverIndex : voiceoverIndex;

        Services.OnlineCinemaLeaf? leaf;
        if (playlist.Seasons is { Count: > 0 } seasons)
        {
            // A new season/episode may have fewer episodes or voiceovers:
            // clamp the carried indexes instead of ignoring the switch
            if (seasonIndex >= 0 && seasonIndex < seasons.Count && seasons[seasonIndex].Episodes.Count > 0)
            {
                var episodes = seasons[seasonIndex].Episodes;
                episodeIndex = Math.Clamp(episodeIndex, 0, episodes.Count - 1);
                if (episodes[episodeIndex].Voiceovers.Count > 0)
                {
                    voiceoverIndex = Math.Clamp(voiceoverIndex, 0, episodes[episodeIndex].Voiceovers.Count - 1);
                }
            }

            if (seasonIndex < 0 || seasonIndex >= seasons.Count ||
                episodeIndex < 0 || episodeIndex >= seasons[seasonIndex].Episodes.Count ||
                voiceoverIndex < 0 || voiceoverIndex >= seasons[seasonIndex].Episodes[episodeIndex].Voiceovers.Count)
            {
                return false;
            }

            leaf = seasons[seasonIndex].Episodes[episodeIndex].Voiceovers[voiceoverIndex];
        }
        else if (playlist.Voiceovers is { Count: > 0 } voiceovers &&
                 voiceoverIndex >= 0 && voiceoverIndex < voiceovers.Count)
        {
            leaf = voiceovers[voiceoverIndex];
        }
        else
        {
            return false;
        }

        // Film: a voiceover switch stays at the position; series: only within
        // the same episode
        var sameEpisode = playlist.Seasons == null ||
                          (seasonIndex == OcSeasonIndex && episodeIndex == OcEpisodeIndex);
        var resume = sameEpisode && Player is { } current ? current.Position : TimeSpan.Zero;
        OcSeasonIndex = seasonIndex;
        OcEpisodeIndex = episodeIndex;
        OcVoiceoverIndex = voiceoverIndex;

        IsBuffering = true;
        Services.OnlineCinemaStream? resolved;
        try
        {
            // nextembed series episodes: pre-resolved, but their variants
            // (mini-masters) are built lazily on first play
            if (leaf.ResolvedUrl != null && leaf.Variants.Count == 0 && string.IsNullOrEmpty(leaf.Data))
            {
                await _onlineCinemaResolver.EnrichNextEmbedLeafVariantsAsync(leaf);
            }

            // Alloha: signed links live ~a minute and the CDN session declares
            // one rendition — every switch resolves fresh
            var alloha = IsAllohaLeaf(leaf);
            if (alloha)
            {
                leaf.ResolvedUrl = null;
                leaf.Variants.Clear();
            }

            resolved = leaf.ResolvedUrl != null
                ? LeafStream(leaf)
                : await _onlineCinemaResolver.ResolveLeafAsync(leaf.Origin, leaf.Data, leaf.EmbedUrl);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: резолв листа не удался.");
            StreamError = Services.L.T("OnlineCinema_Resolv_Fail");
            return false;
        }
        finally
        {
            IsBuffering = false;
        }

        if (resolved == null)
        {
            StreamError = Services.L.T("OnlineCinema_Resolv_Fail");
            return false;
        }

        if (leaf.ResolvedUrl == null)
        {
            leaf.ResolvedUrl = resolved.Url;
        }

        foreach (var kv in resolved.Variants)
        {
            leaf.Variants[kv.Key] = kv.Value;
        }

        // Keep the user's quality when the new leaf carries the same rendition;
        // otherwise the PreferredQuality cap from playback settings (max on "Авто")
        var variants = resolved.Variants;
        // The manual rendition wins while the leaf carries it
        var quality = Services.AllohaSession.Instance.PickDesiredQuality(variants.Keys);
        if (quality == null)
        {
            quality = CurrentVodQuality is { } kept && IsRenditionKey(kept) && variants.ContainsKey(kept)
                ? kept
                : Services.StreamService.SelectPreferredVariant(variants.Keys);
        }

        if (IsAllohaLeaf(leaf) && quality != null && Services.AllohaSession.Instance.DeclaredQuality != quality)
        {
            await Services.AllohaSession.Instance.DeclareQualityAsync(quality);
        }

        var url = quality != null ? variants[quality] : resolved.Url;
        _logger.LogInformation(
            "Онлайн-кинотеатр: озвучка «{Label}» — качество {Quality}, поток {Url}",
            leaf.Label, quality ?? "Авто", url);
        await StartPlaybackAsync(_vodChannel, url, archiveEntry: null, isVod: true,
            vodVariants: variants.Count > 0 ? variants : null,
            vodQuality: quality, resumePosition: resume > TimeSpan.Zero ? resume : null,
            onlineCinemaPlaylist: playlist, onlineCinemaLeafSwitch: true);
        return true;
    }

    private bool _leafSwitchRunning;

    private static bool IsRenditionKey(string key) =>
        key.EndsWith('p') && int.TryParse(key[..^1], out _);

    // Pre-resolved leaf: a fresh stream over the cached URL and renditions
    private static Services.OnlineCinemaStream LeafStream(Services.OnlineCinemaLeaf leaf)
    {
        var stream = new Services.OnlineCinemaStream { Url = leaf.ResolvedUrl ?? string.Empty };
        foreach (var kv in leaf.Variants)
        {
            stream.Variants[kv.Key] = kv.Value;
        }

        return stream;
    }

    // Leaf currently selected by the season/episode/voiceover pickers
    private Services.OnlineCinemaLeaf? CurrentOnlineCinemaLeaf()
    {
        var playlist = OnlineCinemaPlaylist;
        if (playlist == null)
        {
            return null;
        }

        if (playlist.Seasons is { Count: > 0 } seasons &&
            OcSeasonIndex >= 0 && OcSeasonIndex < seasons.Count &&
            OcEpisodeIndex >= 0 && OcEpisodeIndex < seasons[OcSeasonIndex].Episodes.Count)
        {
            var voiceovers = seasons[OcSeasonIndex].Episodes[OcEpisodeIndex].Voiceovers;
            if (OcVoiceoverIndex >= 0 && OcVoiceoverIndex < voiceovers.Count)
            {
                return voiceovers[OcVoiceoverIndex];
            }
        }
        else if (playlist.Voiceovers is { Count: > 0 } voiceovers &&
                 OcVoiceoverIndex >= 0 && OcVoiceoverIndex < voiceovers.Count)
        {
            return voiceovers[OcVoiceoverIndex];
        }

        return null;
    }

    // Resolve the download links for the currently playing voiceover/episode
    // and queue a download row into the manager. Returns null on success, an
    // error message (already localized) otherwise
    public async Task<string?> StartOnlineCinemaDownloadAsync(string targetFolder)
    {
        // Nextembed-style stream: no cinemar download window exists — download
        // the HLS master (current quality's mini-master) via ffmpeg remux.
        // Films with a synthesized audio-group playlist carry no api data —
        // same treatment
        if (OnlineCinemaPlaylist == null ||
            CurrentOnlineCinemaLeaf() is not { Data.Length: > 0 } leaf)
        {
            return await StartHlsDownloadAsync(targetFolder);
        }

        if (_vodChannel == null)
        {
            return Services.L.T("OnlineCinema_Resolv_Fail");
        }

        var options = await _onlineCinemaResolver.GetDownloadOptionsAsync(leaf.Origin, leaf.Data, leaf.EmbedUrl);
        var option = PickDownloadOption(options, CurrentVodQuality);
        if (option == null)
        {
            _logger.LogInformation("Онлайн-кинотеатр: ссылки на скачивание не найдены.");
            return Services.L.T("OnlineCinema_Ssilok_Net");
        }

        var fileName = Services.OnlineCinemaDownloadService.BuildFileName(DownloadNameParts(leaf), option.Quality);
        return _downloadManager.Start(new Services.OnlineCinemaDownloadRequest
        {
            Url = option.Url,
            FileName = fileName,
            TargetPath = Path.Combine(targetFolder, fileName),
            Quality = option.Quality,
            Origin = leaf.Origin,
            LeafData = leaf.Data,
            EmbedUrl = leaf.EmbedUrl,
            FreshUrl = () => FreshDownloadUrlAsync(leaf, option.Quality)
        }) == null
            ? Services.L.T("OnlineCinema_Skachivanie_Idyot")
            : null;
    }

    // HLS remux download of the currently playing nextembed stream
    // HLS remux download of the currently playing nextembed stream. The
    // link is resolved FRESH at download time — signatures minted at play
    // start go stale within minutes. The film is paused first: the CDN
    // allows a single session per IP, and an active playback blocks both
    // the fresh resolve and the download itself
    private async Task<string?> StartHlsDownloadAsync(string targetFolder)
    {
        if (_vodChannel == null || string.IsNullOrEmpty(_vodChannel.PageUrl))
        {
            return Services.L.T("OnlineCinema_Resolv_Fail");
        }

        var quality = CurrentVodQuality is { } q && IsRenditionKey(q) ? q : null;
        var pageUrl = _vodChannel.PageUrl!;
        var leaf = CurrentOnlineCinemaLeaf();

        // Pause before resolving: playback holds the CDN session
        Player?.Pause();

        var episodeKey = leaf is { } l && l.SeasonNumber > 0 ? $"s{l.SeasonNumber}e{l.EpisodeNumber}" : null;
        var hlsUrl = await _onlineCinemaResolver.ResolveFreshHlsUrlAsync(pageUrl, quality, episodeKey);
        if (string.IsNullOrEmpty(hlsUrl))
        {
            return Services.L.T("OnlineCinema_Ssilok_Net");
        }

        var nameParts = leaf is { } currentLeaf
            ? DownloadNameParts(currentLeaf)
            : new List<string> { _vodChannel.Name ?? "video" };
        var fileName = Services.OnlineCinemaDownloadService.BuildFileName(nameParts, quality ?? "auto");
        return _downloadManager.Start(new Services.OnlineCinemaDownloadRequest
        {
            Url = hlsUrl,
            FileName = fileName,
            TargetPath = Path.Combine(targetFolder, fileName),
            Quality = quality ?? "auto",
            PageUrl = pageUrl,
            IsHls = true,
            EpisodeKey = episodeKey ?? string.Empty,
            FreshUrl = () => _onlineCinemaResolver.ResolveFreshHlsUrlAsync(pageUrl, quality, episodeKey)
        }) == null
            ? Services.L.T("OnlineCinema_Skachivanie_Idyot")
            : null;
    }

    // Fresh CDN link for the same quality — the old token expires after the
    // hour, while the .part offset stays valid (same file, same quality)
    private async Task<string?> FreshDownloadUrlAsync(Services.OnlineCinemaLeaf leaf, string quality)
    {
        try
        {
            var options = await _onlineCinemaResolver.GetDownloadOptionsAsync(leaf.Origin, leaf.Data, leaf.EmbedUrl);
            return PickDownloadOption(options, quality)?.Url;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: не удалось обновить ссылку для докачки.");
            return null;
        }
    }

    // Exact preferred quality, else the nearest rendition below it, else the
    // highest (options come sorted descending)
    private static Services.OnlineCinemaDownloadOption? PickDownloadOption(
        List<Services.OnlineCinemaDownloadOption> options, string? preferred)
    {
        if (options.Count == 0)
        {
            return null;
        }

        if (preferred is { } rendition && IsRenditionKey(rendition))
        {
            var wanted = int.Parse(rendition[..^1]);
            var option = options.FirstOrDefault(o => o.Quality == rendition) ??
                         options.LastOrDefault(o => int.Parse(o.Quality[..^1]) <= wanted);
            if (option != null)
            {
                return option;
            }
        }

        return options[0];
    }

    private List<string> DownloadNameParts(Services.OnlineCinemaLeaf leaf)
    {
        var parts = new List<string> { _vodChannel?.Name ?? "video" };
        if (OnlineCinemaPlaylist?.Seasons is { Count: > 0 } seasons &&
            OcSeasonIndex >= 0 && OcSeasonIndex < seasons.Count)
        {
            var season = seasons[OcSeasonIndex];
            parts.Add(season.Label);
            if (OcEpisodeIndex >= 0 && OcEpisodeIndex < season.Episodes.Count)
            {
                parts.Add(season.Episodes[OcEpisodeIndex].Label);
            }
        }

        parts.Add(leaf.Label);
        return parts;
    }


    public async Task PlayVodEpisodeAsync(int index)
    {
        if (!IsVodPlaying || _vodChannel == null ||
            index < 0 || index >= _vodEpisodes.Count)
        {
            return;
        }

        var episode = _vodEpisodes[index];
        _logger.LogInformation("VOD: серия {Current} → {Next} («{Title}»).",
            CurrentVodEpisodeIndex + 1, index + 1, episode.Title);
        // Carry the current quality over; if the new episode lacks it, the
        // PreferredQuality cap beats the master (FFmpeg's own default is lowest)
        var quality = CurrentVodQuality;
        if (quality == null || (episode.Variants.Count > 0 && !episode.Variants.ContainsKey(quality)))
        {
            quality = Services.StreamService.SelectPreferredVariant(episode.Variants.Keys);
        }

        await StartPlaybackAsync(_vodChannel, episode.StreamUrl, archiveEntry: null, isVod: true,
            vodVariants: episode.Variants.Count > 0 ? episode.Variants : null,
            vodQuality: quality,
            vodEpisodes: _vodEpisodes, vodEpisodeIndex: index);
    }


    public event EventHandler? VodStateChanged;

    private IReadOnlyList<string> _audioTrackLabels = Array.Empty<string>();


    // Labels like "Track 1 (rus)" for the audio track picker on the player overlay
    public IReadOnlyList<string> AudioTrackLabels
    {
        get => _audioTrackLabels;
        private set => SetProperty(ref _audioTrackLabels, value);
    }

    private int _currentAudioTrackIndex;

    public int CurrentAudioTrackIndex
    {
        get => _currentAudioTrackIndex;
        private set => SetProperty(ref _currentAudioTrackIndex, value);
    }


    public void SelectAudioTrack(int index)
    {
        if (Player is null || !_streamService.TrySelectAudioTrack(Player, index))
        {
            return;
        }

        CurrentAudioTrackIndex = index;
        _logger.LogInformation(
            "Аудиодорожка: выбрана вручную дорожка {Index} из {Count}.", index + 1, AudioTrackLabels.Count);
    }


    private void RefreshAudioTracks()
    {
        if (Player is null)
        {
            AudioTrackLabels = Array.Empty<string>();
            CurrentAudioTrackIndex = -1;
            return;
        }

        var tracks = _streamService.GetAudioTracks(Player);

        // Unlabeled multi-audio is usually one audio duplicated per HLS rendition (OttPlayer shows it
        // as a single track) — a picker over identical tracks is meaningless, so hide it
        var hasLanguage = tracks.Any(t => !string.IsNullOrWhiteSpace(t.Language));
        if (tracks.Count > 1 && !hasLanguage)
        {
            AudioTrackLabels = Array.Empty<string>();
            CurrentAudioTrackIndex = -1;
            return;
        }

        var labels = new List<string>(tracks.Count);
        foreach (var track in tracks)
        {
            var baseLabel = string.Format(L.T("Audio_Dorozhka_N"), track.Index + 1);
            labels.Add(string.IsNullOrWhiteSpace(track.Language) ? baseLabel : $"{baseLabel} ({track.Language})");
        }

        AudioTrackLabels = labels;
        CurrentAudioTrackIndex = _streamService.GetSelectedAudioTrackIndex(Player);
    }

    private double _vodPositionSeconds;
    private double _vodDurationSeconds;


    public bool IsVodSeeking { get; set; }

    public double VodPositionSeconds
    {
        get => _vodPositionSeconds;
        private set => SetProperty(ref _vodPositionSeconds, value);
    }

    public double VodDurationSeconds
    {
        get => _vodDurationSeconds;
        private set => SetProperty(ref _vodDurationSeconds, value);
    }

    public string VodPositionText { get; private set; } = "00:00";
    public string VodDurationText { get; private set; } = "00:00";


    public void RefreshVodPosition()
    {
        if (!IsVodPlaying || Player?.PlaybackSession == null)
        {
            return;
        }

        try
        {
            VodDurationSeconds = Player.PlaybackSession.NaturalDuration.TotalSeconds;
            if (!IsVodSeeking)
            {
                VodPositionSeconds = Player.PlaybackSession.Position.TotalSeconds;
            }

            // keeps the alloha WS heartbeat in sync with the real position
            Services.AllohaSession.Instance.ReportPosition(VodPositionSeconds);
            VodPositionText = FormatArchiveTime(VodPositionSeconds);
            VodDurationText = FormatArchiveTime(VodDurationSeconds);
            OnPropertyChanged(nameof(VodPositionText));
            OnPropertyChanged(nameof(VodDurationText));
        }
        catch (Exception ex)
        {

            _logger.LogDebug(ex, "VOD: позиция недоступна.");
        }
    }


    public void SeekVod(double positionSeconds)
    {
        if (!IsVodPlaying || Player?.PlaybackSession == null)
        {
            return;
        }

        var duration = Player.PlaybackSession.NaturalDuration.TotalSeconds;
        if (duration > 0)
        {
            positionSeconds = Math.Clamp(positionSeconds, 0.0, Math.Max(0.0, duration - 1));
        }

        try
        {
            Player.PlaybackSession.Position = TimeSpan.FromSeconds(positionSeconds);
            VodPositionSeconds = positionSeconds;
            Services.AllohaSession.Instance.ReportSeek(positionSeconds);
            _logger.LogInformation("VOD: перемотка на {Position}.", TimeSpan.FromSeconds(positionSeconds));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "VOD: перемотка на {Position} не удалась.", positionSeconds);
        }
    }

    public EPGEntry? ArchiveEntry { get; private set; }

    private ChannelViewModel? _archiveChannel;
    private DateTime _archivePlayStartWallUtc;
    private DateTime _archiveStartPosition;
    private TimeSpan _archivePausedTotal;
    private DateTime? _archivePausedAtUtc;
    private double _archivePositionSeconds;
    private double _archiveDurationSeconds;


    public bool IsArchiveSeeking { get; set; }


    public double ArchivePositionSeconds
    {
        get => _archivePositionSeconds;
        private set => SetProperty(ref _archivePositionSeconds, value);
    }


    public double ArchiveDurationSeconds
    {
        get => _archiveDurationSeconds;
        private set => SetProperty(ref _archiveDurationSeconds, value);
    }


    public string ArchivePositionText { get; private set; } = "00:00";


    public string ArchiveDurationText { get; private set; } = "00:00";


    public void RefreshArchivePosition()
    {
        if (!IsArchivePlaying || ArchiveEntry == null)
        {
            return;
        }

        var wallElapsed = DateTime.UtcNow - _archivePlayStartWallUtc - _archivePausedTotal;
        if (_archivePausedAtUtc is { } pausedAt)
        {
            wallElapsed -= DateTime.UtcNow - pausedAt;
        }

        var position = (_archiveStartPosition - ArchiveEntry.StartTime).TotalSeconds + wallElapsed.TotalSeconds;
        var total = (ArchiveEntry.EndTime - ArchiveEntry.StartTime).TotalSeconds;
        var liveEdge = (DateTime.Now - ArchiveEntry.StartTime).TotalSeconds;

        ArchivePositionSeconds = Math.Clamp(position, 0.0, Math.Min(total, Math.Max(0.0, liveEdge)));
        ArchiveDurationSeconds = Math.Max(1.0, total);
        ArchivePositionText = FormatArchiveTime(ArchivePositionSeconds);
        ArchiveDurationText = FormatArchiveTime(ArchiveDurationSeconds);

        OnPropertyChanged(nameof(ArchivePositionText));
        OnPropertyChanged(nameof(ArchiveDurationText));
    }


    public async Task SeekArchiveAsync(double positionSeconds)
    {
        if (!IsArchivePlaying || ArchiveEntry == null ||
            _archiveChannel == null || string.IsNullOrWhiteSpace(_archiveChannel.StreamUrl))
        {
            return;
        }

        var start = ArchiveEntry.StartTime + TimeSpan.FromSeconds(Math.Max(0, positionSeconds));

        var liveEdge = DateTime.Now.AddSeconds(-5);
        if (start > liveEdge)
        {
            start = liveEdge;
        }

        var url = ArchiveUrlBuilder.BuildUrl(_archiveChannel.StreamUrl, start);
        _logger.LogInformation(
            "Перемотка архива: передача {Program} [{Start:HH:mm:ss}-{End:HH:mm:ss}], позиция {Position:F0} c, новая точка старта {SeekStart:HH:mm:ss}.",
            ArchiveEntry.ProgramName, ArchiveEntry.StartTime, ArchiveEntry.EndTime, positionSeconds, start);
        await StartPlaybackAsync(_archiveChannel, url, ArchiveEntry, archivePlayStart: start);
    }


    internal static string FormatArchiveTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1
            ? t.ToString(@"h\:mm\:ss")
            : t.ToString(@"mm\:ss");
    }


    public double? LastUserVolume { get; set; }


    public event EventHandler? PlayerChanged;


    public event EventHandler? ArchiveStateChanged;

    public PlayerViewModel(IStreamService streamService, ISettingsService settingsService,
        Services.IOnlineCinemaStreamResolver onlineCinemaResolver,
        Services.OnlineCinemaDownloadManager downloadManager, ILogger<PlayerViewModel> logger)
    {
        _streamService = streamService;
        _settingsService = settingsService;
        _onlineCinemaResolver = onlineCinemaResolver;
        _downloadManager = downloadManager;
        _logger = logger;
        _downloadManager.Changed += (_, _) => _ = SaveDownloadsAsync();
    }

    // Restores the persisted downloads list after a restart: unfinished rows
    // come back Paused (resumable), finished ones stay openable. Called from
    // the UI thread once at startup
    public async Task RestoreDownloadsAsync()
    {
        try
        {
            var settings = await _settingsService.LoadAsync();
            foreach (var entry in settings.OnlineCinemaDownloads.AsEnumerable().Reverse())
            {
                if (!entry.IsCompleted && !File.Exists(entry.TargetPath + ".part"))
                {
                    continue; // nothing on disk to continue
                }

                if (entry.IsCompleted && !File.Exists(entry.TargetPath))
                {
                    continue; // the user deleted the finished file
                }

                var request = new Services.OnlineCinemaDownloadRequest
                {
                    Url = entry.Url,
                    FileName = entry.FileName,
                    TargetPath = entry.TargetPath,
                    Quality = entry.Quality,
                    Origin = entry.Origin,
                    LeafData = entry.LeafData,
                    EmbedUrl = entry.EmbedUrl,
                    PageUrl = entry.PageUrl,
                    IsHls = entry.IsHls,
                    EpisodeKey = entry.EpisodeKey,
                    FreshUrl = entry.IsHls
                        ? () => _onlineCinemaResolver.ResolveFreshHlsUrlAsync(entry.PageUrl, entry.Quality)
                        : () => FreshDownloadUrlAsync(
                            new Services.OnlineCinemaLeaf
                            {
                                Origin = entry.Origin,
                                Data = entry.LeafData,
                                EmbedUrl = entry.EmbedUrl
                            }, entry.Quality)
                };

                if (entry.IsCompleted)
                {
                    _downloadManager.RestoreCompleted(request);
                }
                else
                {
                    _downloadManager.RestorePaused(request);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: не удалось восстановить список скачиваний.");
        }
    }

    private async Task SaveDownloadsAsync()
    {
        try
        {
            var settings = await _settingsService.LoadAsync();
            settings.OnlineCinemaDownloads = _downloadManager.Items.Select(i => new Models.OnlineCinemaDownloadEntry
            {
                Url = i.Url,
                FileName = i.FileName,
                TargetPath = i.TargetPath,
                Quality = i.Request.Quality,
                Origin = i.Request.Origin,
                LeafData = i.Request.LeafData,
                EmbedUrl = i.Request.EmbedUrl,
                PageUrl = i.Request.PageUrl,
                IsHls = i.Request.IsHls,
                EpisodeKey = i.Request.EpisodeKey,
                IsCompleted = i.IsCompleted
            }).ToList();
            await _settingsService.SaveAsync(settings);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Онлайн-кинотеатр: не удалось сохранить список скачиваний.");
        }
    }


    public async Task PlayLiveAsync(ChannelViewModel channel)
    {
        if (string.IsNullOrWhiteSpace(channel.StreamUrl))
        {
            StreamError = L.T("U_Kanala_Ne_Ukazan_URL_Potoka");
            return;
        }

        await StartPlaybackAsync(channel, channel.StreamUrl, archiveEntry: null);
    }


    public async Task StartPlaybackAsync(ChannelViewModel channel, string streamUrl, EPGEntry? archiveEntry, DateTime? archivePlayStart = null, bool isVod = false, Dictionary<string, string>? vodVariants = null, string? vodQuality = null, TimeSpan? resumePosition = null, IReadOnlyList<PortalEpisode>? vodEpisodes = null, int vodEpisodeIndex = -1, Services.OnlineCinemaPlaylist? onlineCinemaPlaylist = null, bool onlineCinemaLeafSwitch = false, (int SeasonIndex, int EpisodeIndex)? onlineCinemaResume = null)
    {

        Services.UiTrace.Mark("play.begin");
        Stop();
        Services.UiTrace.Mark("play.stopped");
        var generation = _playbackGeneration;
        _zapCts?.Cancel();
        // No Dispose: token may still be registered in an in-flight CreatePlayerAsync
        _zapCts = new System.Threading.CancellationTokenSource();
        var zapCts = _zapCts;

        StreamError = null;
        IsBuffering = true;
        _lastStreamUrl = streamUrl;

        // Manual start re-arms the stall watchdog budget; a watchdog restart keeps its own count
        EnsureStallWatchdog();
        if (_stallAutoRestart)
        {
            _stallAutoRestart = false;
        }
        else
        {
            _stallRestarts = 0;
            _stallBackoffSeconds = 0;
            _stallNextRestartUtc = null;
        }

            var startWait = System.Diagnostics.Stopwatch.StartNew();
            var streamSettings = await _settingsService.LoadAsync();
            var streamConfig = new PlaybackConfig(
                streamSettings.DecoderMode,
                streamSettings.AudioNormalization,
                streamSettings.AudioVolumeBoost,
                streamSettings.ReadAheadSeconds,
                streamSettings.VodReadAheadSeconds,
                streamSettings.DiagnosticStreamProxy,
                streamSettings.VideoUpscaler,
                streamSettings.FrameServerRender,
                streamSettings.PreferredAudioLanguage,
                streamSettings.PrebufferSeconds,
                streamSettings.VodPrebufferSeconds);
            Services.UiTrace.Mark("play.open");
            try
            {
                var player = await _streamService.CreatePlayerAsync(streamUrl, streamConfig, isVod, zapCts.Token);
            Services.UiTrace.Mark("play.opened");
            if (generation != _playbackGeneration)
            {


                _logger.LogInformation(
                    "ЗАПУСК-ТАЙМИНГ: запуск «{Channel}» устарел (поколение {Generation}/{Current}) — освобождаем без воспроизведения.",
                    channel.Name, generation, _playbackGeneration);
                try
                {
                    player.MediaFailed -= OnMediaFailed;
                    _streamService.ReleasePlayer(player);
                }
                catch
                {

                }
                return;
            }
            _logger.LogInformation(
                "ЗАПУСК-ТАЙМИНГ: CreatePlayerAsync «{Channel}» занял {Ms:F0} мс.",
                channel.Name, startWait.Elapsed.TotalMilliseconds);
            player.MediaFailed += OnMediaFailed;

            if (IsMuted)
            {
                player.Volume = 0;
            }
            else if (LastUserVolume.HasValue)
            {
                player.Volume = LastUserVolume.Value;
            }

            Player = player;
            RefreshAudioTracks();
            EnsureDisplayRequest();
            CurrentPlayerChannelId = channel.Id;
            IsArchivePlaying = archiveEntry != null;
            IsVodPlaying = isVod && archiveEntry == null;
            // Live stall watchdog restarts the plain live stream (archive and VOD have their own paths)
            _liveChannel = archiveEntry == null && !isVod ? channel : null;
            OnlineCinemaPlaylist = isVod ? onlineCinemaPlaylist : null;
            if (OnlineCinemaPlaylist != null)
            {
                // New film resets the tree position; a leaf switch keeps it
                // (indexes are already set by PlayOnlineCinemaLeafAsync);
                // a series resume points at the saved season/episode.
                // _vodChannel is nulled by Stop(), so it cannot discriminate here
                if (onlineCinemaResume is { } savedLeaf)
                {
                    OcSeasonIndex = Math.Max(0, savedLeaf.SeasonIndex);
                    OcEpisodeIndex = Math.Max(0, savedLeaf.EpisodeIndex);
                    OcVoiceoverIndex = 0;
                }
                else if (onlineCinemaLeafSwitch)
                {
                    OcSeasonIndex = Math.Max(0, OcSeasonIndex);
                    OcEpisodeIndex = Math.Max(0, OcEpisodeIndex);
                    OcVoiceoverIndex = Math.Max(0, OcVoiceoverIndex);
                }
                else
                {
                    OcSeasonIndex = 0;
                    OcEpisodeIndex = 0;
                    OcVoiceoverIndex = 0;
                }
            }

            if (IsVodPlaying)
            {
                _vodChannel = channel;
                if (vodVariants is { Count: > 0 })
                {

                    _vodVariantUrls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in vodVariants)
                    {
                        _vodVariantUrls[VodQualityLabel(kv.Key)] = kv.Value;
                    }
                }

                if (vodEpisodes is { Count: > 0 })
                {
                    _vodEpisodes = vodEpisodes.ToList();
                    VodEpisodes = _vodEpisodes;
                    CurrentVodEpisodeIndex = vodEpisodeIndex;
                }

                // Episodes often come as a single master.m3u8 without a portal variants dict —
                // offer the renditions parsed from the master playlist, with the master itself as "Авто"
                var masterApplied = false;
                if (_vodVariantUrls.Count == 0 &&
                    _streamService.TryGetVodMasterVariants(player, out var masterVariants))
                {
                    masterVariants["Авто"] = streamUrl;
                    SetVodVariants(masterVariants);
                    masterApplied = true;
                }

                VodQualities = OrderVodQualities(_vodVariantUrls.Keys);
                if (vodQuality is { } requested && VodQualities.Contains(requested))
                {
                    CurrentVodQuality = requested;
                }
                else if (vodQuality is null && masterApplied && _vodVariantUrls.ContainsKey("Авто"))
                {
                    CurrentVodQuality = "Авто";
                }
                else
                {
                    CurrentVodQuality = null;
                }

                if (resumePosition is { } resume && resume > TimeSpan.Zero)
                {
                    try
                    {
                        player.Position = resume;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "VOD: не удалось перемотать на прежнюю позицию {Position}.", resume);
                    }
                }
            }
            else
            {
                _vodChannel = null;
                _vodVariantUrls = new Dictionary<string, string>();
                VodQualities = Array.Empty<string>();
                CurrentVodQuality = null;
                _vodEpisodes = new List<PortalEpisode>();
                VodEpisodes = Array.Empty<PortalEpisode>();
                CurrentVodEpisodeIndex = -1;
            }

            ArchiveEntry = archiveEntry;
            StreamId = streamUrl;
            channel.IsPlaying = true;

            if (archiveEntry != null)
            {
                _archiveChannel = channel;
                _archivePlayStartWallUtc = DateTime.UtcNow;
                _archiveStartPosition = archivePlayStart ?? archiveEntry.StartTime;
                _archivePausedTotal = TimeSpan.Zero;
                _archivePausedAtUtc = null;
                ArchivePositionSeconds = Math.Max(0,
                    (_archiveStartPosition - archiveEntry.StartTime).TotalSeconds);
                ArchiveDurationSeconds = Math.Max(1,
                    (archiveEntry.EndTime - archiveEntry.StartTime).TotalSeconds);
            }

            PlayerChanged?.Invoke(this, EventArgs.Empty);
            ArchiveStateChanged?.Invoke(this, EventArgs.Empty);
            VodStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (generation != _playbackGeneration || zapCts.IsCancellationRequested)
        {
            // Stale or cancelled zap — not an error
            _logger.LogInformation("StartPlaybackAsync: запуск «{Channel}» отменён.", channel.Name);
            channel.IsPlaying = false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "StartPlaybackAsync: канал {ChannelId}, url {Url}.", channel.Id, streamUrl);
            StreamError = string.Format(L.T("Ne_Udalos_Vosproizvesti_Potok_0"), ex.Message, ex.Message);
            channel.IsPlaying = false;
        }
        finally
        {
            IsBuffering = false;
        }
    }

    private bool _displayRequested;
    private readonly Windows.System.Display.DisplayRequest _displayRequest = new();

    private int _playbackGeneration;

    // Cancelled on Stop()/new playback so a hung stream open can't linger
    private System.Threading.CancellationTokenSource? _zapCts;

    private void EnsureDisplayRequest()
    {
        if (_displayRequested)
        {
            return;
        }
        try
        {
            _displayRequest.RequestActive();
            _displayRequested = true;
            _logger.LogDebug("DisplayRequest: активен (экран не гаснет)");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DisplayRequest: RequestActive не сработал");
        }
    }

    private void ReleaseDisplayRequest()
    {
        if (!_displayRequested)
        {
            return;
        }
        try
        {
            _displayRequest.RequestRelease();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DisplayRequest: RequestRelease не сработал");
        }
        _displayRequested = false;
    }


    public void Stop()
    {
        _playbackGeneration++;
        try { _zapCts?.Cancel(); } catch (ObjectDisposedException) { }
        ReleaseDisplayRequest();
        if (Player == null)
        {
            return;
        }

        var player = Player;
        Player = null;
        CurrentPlayerChannelId = null;
        IsArchivePlaying = false;
        IsVodPlaying = false;
        _vodChannel = null;
        _liveChannel = null;
        _vodVariantUrls = new Dictionary<string, string>();
        VodQualities = Array.Empty<string>();
        CurrentVodQuality = null;
        _vodEpisodes = new List<PortalEpisode>();
        VodEpisodes = Array.Empty<PortalEpisode>();
        CurrentVodEpisodeIndex = -1;
        ArchiveEntry = null;
        _archiveChannel = null;
        _archivePausedAtUtc = null;

        PlayerChanged?.Invoke(this, EventArgs.Empty);
        ArchiveStateChanged?.Invoke(this, EventArgs.Empty);
        VodStateChanged?.Invoke(this, EventArgs.Empty);

        player.MediaFailed -= OnMediaFailed;
        _streamService.ReleasePlayer(player);
    }


    public bool ToggleArchivePause(ChannelViewModel? selectedChannel)
    {
        var player = Player;
        if (player == null || selectedChannel == null || CurrentPlayerChannelId != selectedChannel.Id)
        {
            return false;
        }

        if (selectedChannel.IsPlaying)
        {


            _archivePausedAtUtc = DateTime.UtcNow;
            player.Pause();
            // alloha WS: mirror the browser player's state events
            if (IsVodPlaying)
            {
                Services.AllohaSession.Instance.ReportPaused(player.Position.TotalSeconds);
            }

            selectedChannel.IsPlaying = false;
        }
        else
        {
            TimeSpan pausedFor = TimeSpan.Zero;
            if (_archivePausedAtUtc is { } pausedAt)
            {
                pausedFor = DateTime.UtcNow - pausedAt;
                _archivePausedTotal += DateTime.UtcNow - pausedAt;
                _archivePausedAtUtc = null;
            }

            // Long pause: the read-ahead filled up and the idle CDN connection
            // silently died (NAT/CDN idle timeout) — plain Play() stutters on
            // rw_timeouts until the buffer refills. Reopen fresh at the moment
            // where the user paused
            if (pausedFor > TimeSpan.FromSeconds(60))
            {
                if (IsVodPlaying && _vodChannel is { IsLocalFile: false } &&
                    player.PlaybackSession != null)
                {
                    var vodResume = player.Position;
                    _ = ReopenVodAsync(vodResume, $"пауза {pausedFor.TotalSeconds:F0} с");
                    ArchiveStateChanged?.Invoke(this, EventArgs.Empty);
                    return true;
                }

                if (IsArchivePlaying && ArchiveEntry != null && _archiveChannel != null)
                {
                    RefreshArchivePosition();
                    var archiveAt = ArchivePositionSeconds;
                    _logger.LogInformation(
                        "Архив: пауза {Seconds:F0} с — переоткрытие на текущей позиции {Position:F0} с.",
                        pausedFor.TotalSeconds, archiveAt);
                    _ = SeekArchiveAsync(archiveAt);
                    ArchiveStateChanged?.Invoke(this, EventArgs.Empty);
                    return true;
                }
            }

            player.Play();
            // alloha WS: mirror the browser player's state events
            if (IsVodPlaying)
            {
                Services.AllohaSession.Instance.ReportResumed(player.Position.TotalSeconds);
            }

            selectedChannel.IsPlaying = true;
        }

        ArchiveStateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }


    public void ResetArchiveState()
    {
        IsArchivePlaying = false;
        ArchiveEntry = null;
        ArchiveStateChanged?.Invoke(this, EventArgs.Empty);
    }


    public void SetVodVariants(Dictionary<string, string> variants)
    {
        if (!IsVodPlaying || variants.Count == 0)
        {
            return;
        }

        foreach (var pair in variants)
        {
            _vodVariantUrls[VodQualityLabel(pair.Key)] = pair.Value;
        }

        VodQualities = OrderVodQualities(_vodVariantUrls.Keys);
        VodStateChanged?.Invoke(this, EventArgs.Empty);
    }


    public async Task SwitchVodQualityAsync(string quality)
    {
        if (!IsVodPlaying || _vodChannel == null || !_vodVariantUrls.TryGetValue(quality, out var url))
        {
            return;
        }

        var resume = Player?.Position ?? TimeSpan.Zero;
        _logger.LogInformation("VOD: качество {Current} → {Next} (позиция {Position}).",
            CurrentVodQuality ?? "?", quality, resume);
        // Keep the online-cinema tree alive across a rendition switch
        var ocPlaylist = OnlineCinemaPlaylist;

        // The menu ticks the target at once: the switch below can take
        // seconds; a switch already running is left to finish
        var previous = CurrentVodQuality;
        CurrentVodQuality = quality;
        VodStateChanged?.Invoke(this, EventArgs.Empty);

        if (ocPlaylist != null && IsAllohaLeaf(CurrentOnlineCinemaLeaf()))
        {
            // Alloha binds the CDN token to the declared rendition: the new
            // quality needs a fresh resolve with its own session declaration
            Services.AllohaSession.Instance.DesiredQuality = quality;
            if (await PlayOnlineCinemaLeafAsync(-1, -1, -1))
            {
                return;
            }

            // The resolve failed: the playing rendition is still the old one
            CurrentVodQuality = previous;
            VodStateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        await StartPlaybackAsync(_vodChannel, url, archiveEntry: null, isVod: true,
            vodVariants: _vodVariantUrls, vodQuality: quality, resumePosition: resume,
            onlineCinemaPlaylist: ocPlaylist, onlineCinemaLeafSwitch: ocPlaylist != null);
    }


    private static string VodQualityLabel(string key)
    {
        if (key.Equals("auto", StringComparison.OrdinalIgnoreCase) || key == "Авто")
        {
            return "Авто";
        }

        if (key.EndsWith('p') && int.TryParse(key[..^1], out _))
        {
            return key;
        }

        return key + "p";
    }


    private static IReadOnlyList<string> OrderVodQualities(IEnumerable<string> labels)
    {
        static string? NumericKey(string label) =>
            label.EndsWith('p') && int.TryParse(label[..^1], out var n) ? n.ToString() : null;

        var list = labels.Distinct().ToList();
        var auto = list.Where(l => l == "Авто").ToList();
        var numeric = list.Where(l => NumericKey(l) != null && l != "Авто")
            .OrderByDescending(l => int.Parse(l[..^1]))
            .ToList();
        var other = list.Where(l => l != "Авто" && NumericKey(l) == null)
            .OrderBy(l => l, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return auto.Concat(numeric).Concat(other).ToList();
    }

    private bool _isMuted;
    private double? _volumeBeforeMute;


    public bool IsMuted => _isMuted;


    public void ToggleMute()
    {
        if (_isMuted)
        {
            _isMuted = false;
            var restore = _volumeBeforeMute ?? LastUserVolume ?? 1.0;
            if (restore <= 0.001)
            {

                restore = 1.0;
            }
            _volumeBeforeMute = null;
            if (Player != null)
            {
                Player.Volume = restore;
            }
        }
        else
        {
            _volumeBeforeMute = LastUserVolume ?? Player?.Volume ?? 1.0;
            _isMuted = true;
            if (Player != null)
            {
                Player.Volume = 0;
            }
        }

        OnPropertyChanged(nameof(IsMuted));
    }


    public void ClearMute()
    {
        if (!_isMuted)
        {
            return;
        }

        _isMuted = false;
        _volumeBeforeMute = null;
        OnPropertyChanged(nameof(IsMuted));
    }


    private string _videoUpscaler = VideoUpscaler.Off;

    public string VideoUpscalerMode
    {
        get => _videoUpscaler;
        set => SetProperty(ref _videoUpscaler, value);
    }


    public async Task SetVideoUpscalerAsync(string mode)
    {
        var normalized = VideoUpscaler.Normalize(mode);

        if (VodChannel is { IsLocalFile: true } localChannel &&
            !string.IsNullOrWhiteSpace(localChannel.StreamUrl))
        {
            VideoUpscalerMode = normalized;
            try
            {
                var localSettings = await _settingsService.LoadAsync();
                localSettings.VideoUpscaler = normalized;
                await _settingsService.SaveAsync(localSettings);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Не удалось сохранить пресет улучшения картинки.");
            }

            var resume = VodPositionSeconds;
            if (resume > 0)
            {
                await StartPlaybackAsync(localChannel, localChannel.StreamUrl!, archiveEntry: null,
                    isVod: true, resumePosition: TimeSpan.FromSeconds(resume));
            }
            else
            {
                await StartPlaybackAsync(localChannel, localChannel.StreamUrl!, archiveEntry: null, isVod: true);
            }

            _logger.LogInformation(
                "Пресет улучшения картинки {Mode} применён рестартом локального файла (живая смена фильтров его стопорит).",
                normalized);
            return;
        }

        if (normalized == _videoUpscaler && normalized == VideoUpscaler.Off)
        {

            _streamService.ApplyVideoFilters(Player, normalized);
            return;
        }

        VideoUpscalerMode = normalized;
        _streamService.ApplyVideoFilters(Player, normalized);

        try
        {
            var settings = await _settingsService.LoadAsync();
            settings.VideoUpscaler = normalized;
            await _settingsService.SaveAsync(settings);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось сохранить пресет улучшения картинки.");
        }
    }

    private async void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        _logger.LogError(
            "MediaPlayer.MediaFailed: Status={Status}, Code=0x{Code:x}{Message}",
            args.Error, args.ExtendedErrorCode,
            string.IsNullOrEmpty(args.ErrorMessage) ? string.Empty : $", {args.ErrorMessage}");

        // Stale handler from a released player must not clobber the new playback state
        if (!ReferenceEquals(sender, Player))
        {
            return;
        }

        // Alloha CDN 403 (stale link or token) — one fresh leaf resolve
        // instead of the error card
        if (TryScheduleAllohaRecovery())
        {
            return;
        }

        try
        {
        var errorMsg = args.ErrorMessage ?? args.Error.ToString();
        var diagnostic = await _streamService.DiagnoseStreamUrl(_lastStreamUrl);

        StreamError = $"{L.T("Oshibka_Vosproizvedeniya")}{errorMsg}\n\n{string.Format(L.T("Diagnostika_Prefiks_0"), diagnostic)}";
        IsBuffering = false;
        ResetArchiveState();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OnMediaFailed: не удалось показать диагностику ошибки потока.");
        }
    }

    // UI dispatcher for recovery restarts; set by the page
    public Microsoft.UI.Dispatching.DispatcherQueue? UiDispatcher { get; set; }

    private DateTime _allohaRecoveryAtUtc = DateTime.MinValue;

    private static bool IsAllohaLeaf(Services.OnlineCinemaLeaf? leaf) =>
        leaf is { Data.Length: > 0 } &&
        leaf.Origin.StartsWith("stravers", StringComparison.Ordinal);

    // One fresh resolve of the current Alloha leaf per window at the failed
    // position; false = not an Alloha stream or the attempt was just spent
    private bool TryScheduleAllohaRecovery()
    {
        if (!IsVodPlaying || _vodChannel == null || !IsAllohaLeaf(CurrentOnlineCinemaLeaf()) ||
            DateTime.UtcNow - _allohaRecoveryAtUtc < TimeSpan.FromSeconds(60))
        {
            return false;
        }

        _allohaRecoveryAtUtc = DateTime.UtcNow;
        var position = VodPositionSeconds;
        if (UiDispatcher is { } dispatcher)
        {
            dispatcher.TryEnqueue(() => _ = RecoverAllohaAsync(position));
        }
        else
        {
            _ = RecoverAllohaAsync(position);
        }

        return true;
    }

    private async Task RecoverAllohaAsync(double positionSeconds)
    {
        var leaf = CurrentOnlineCinemaLeaf();
        if (leaf == null || _vodChannel == null || !IsVodPlaying)
        {
            return;
        }

        _logger.LogWarning("Онлайн-кинотеатр: alloha — сбой потока, перерезолв листа на позиции {Position:F0} с.",
            positionSeconds);
        leaf.ResolvedUrl = null;
        leaf.Variants.Clear();
        await PlayOnlineCinemaLeafAsync(-1, -1, -1);
        try
        {
            if (positionSeconds > 0 && Player?.PlaybackSession != null)
            {
                Player.PlaybackSession.Position = TimeSpan.FromSeconds(positionSeconds);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Онлайн-кинотеатр: не удалось вернуть позицию после перерезолва.");
        }
    }
}
