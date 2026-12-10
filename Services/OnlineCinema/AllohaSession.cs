using System;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IptvPlayer.Services;

// CDN token session of the Alloha player: the bnsi answer carries pnr (wss
// endpoint) + pnk (session id); a WebSocket connect + one playback_start
// message makes the server push config_update frames with a fresh edge_hash
// every ttl seconds. Every userplay CDN request must carry the current hash
// in "Accepts-Controls" (verified live: without it — 403). The WS itself
// accepts non-browser TLS, so a plain ClientWebSocket works.
public sealed class AllohaSession : IDisposable
{
    // Latest edge_hash received over the WS (empty until the first frame)
    private string _token = string.Empty;

    private readonly object _gate = new();
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private string _pnr = string.Empty;
    private string _pnk = string.Empty;
    private string _resolution = "1080";
    private int _reconnects;
    // Last known playback position (seconds) reported by the player — rides
    // in the heartbeat playback_start like the browser player's events
    private double _position;
    // The browser player coalesces rapid seeks (~1 event/s); a burst of
    // seeked frames reads as a scripted client
    private static readonly TimeSpan SeekEventInterval = TimeSpan.FromSeconds(1);
    private const int HeartbeatSeconds = 20;
    private long _lastSeekSent;
    private bool _seekPending;
    // Close code 4002: the server throttles the session — every consecutive
    // hit doubles the reconnect pause instead of the plain linear backoff
    private const int ThrottledCloseCode = 4002;
    private static readonly TimeSpan ThrottleBackoffStart = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ThrottleBackoffMax = TimeSpan.FromSeconds(300);
    private int _throttledCloses;
    private int _loopId;
    private string? _desiredQuality;

    public static AllohaSession Instance { get; } = new();

    // Snapshot for the proxy: the session headers set of the moment
    public (string AcceptsControls, string Authorizations) Headers =>
        (_token, StraversClient.GuardToken);

    // The CDN binds every edge_hash to the quality declared in playback_start:
    // segments of another rendition get 403 stream_token_invalid. The session
    // must therefore declare the quality that is actually played
    public string DeclaredQuality
    {
        get
        {
            lock (_gate)
            {
                return _resolution + "p";
            }
        }
    }

    // Manual rendition of the kino player ("720p", null = PreferredQuality
    // cap): the next leaf resolve declares it and starts from it
    public string? DesiredQuality
    {
        get
        {
            lock (_gate)
            {
                return _desiredQuality;
            }
        }
        set
        {
            lock (_gate)
            {
                _desiredQuality = NormalizeQuality(value);
            }
        }
    }

    // The desired rendition among the available ones: exact, else the
    // nearest below; null when nothing is desired or everything is higher
    public string? PickDesiredQuality(IEnumerable<string> keys) => PickQuality(keys, DesiredQuality);

    internal static string? PickQuality(IEnumerable<string> keys, string? wanted)
    {
        if (NormalizeQuality(wanted) is not { } desired)
        {
            return null;
        }

        wanted = desired;

        var renditions = Renditions(keys);
        var height = int.Parse(wanted[..^1]);
        return renditions.Where(r => r.Height == height).Select(r => r.Key).FirstOrDefault()
               ?? NearestBelow(renditions, height);
    }

    // Highest rendition below the height; null when there is none
    private static string? NearestBelow(IEnumerable<(string Key, int Height)> renditions, int height) =>
        renditions.Where(r => r.Height < height)
            .OrderByDescending(r => r.Height)
            .Select(r => r.Key)
            .FirstOrDefault();

    internal static string? NormalizeQuality(string? quality) =>
        quality != null && quality.EndsWith('p') && int.TryParse(quality[..^1], out _) ? quality : null;

    private static List<(string Key, int Height)> Renditions(IEnumerable<string> keys) =>
        keys.Where(k => k.EndsWith('p') && int.TryParse(k[..^1], out _))
            .Select(k => (Key: k, Height: int.Parse(k[..^1])))
            .ToList();

    // Re-declares the played quality on the running session; false = no
    // session or its fresh token did not arrive
    public async Task<bool> DeclareQualityAsync(string quality, CancellationToken ct = default)
    {
        string pnr, pnk;
        lock (_gate)
        {
            pnr = _pnr;
            pnk = _pnk;
        }

        if (NormalizeQuality(quality) == null || pnr.Length == 0)
        {
            return false;
        }

        try
        {
            return await StartReadyAsync(pnr, pnk, quality, ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public bool IsLive => _ws?.State == WebSocketState.Open;

    // (Re)starts the session: bnsi hands out a fresh pnk per answer, so every
    // file resolution reconnects with the new key. Safe to call repeatedly
    public Task StartAsync(string pnr, string pnk, string resolution, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(pnr) || string.IsNullOrEmpty(pnk))
        {
            return Task.CompletedTask;
        }

            lock (_gate)
            {
                _resolution = string.IsNullOrWhiteSpace(resolution) ? "1080" : resolution;
                _throttledCloses = 0;
                // another rendition needs its own declaration
                if (IsLive && _pnr == pnr && _pnk == pnk && _resolution == _resolutionOf(resolution))
            {
                return Task.CompletedTask; // same session already running
            }
        }

        return RestartAsync(pnr, pnk, ct);
    }

    // Starts (or reuses) the session and completes once a token of that
    // session has arrived; the CDN rejects requests sent before it
    public async Task<bool> StartReadyAsync(string pnr, string pnk, string resolution, CancellationToken ct)
    {
        int version;
        lock (_gate)
        {
            // A token of another rendition must not be reused
            if (IsLive && _pnr == pnr && _pnk == pnk && _token.Length > 0 &&
                _resolution == _resolutionOf(resolution))
            {
                return true;
            }

            version = _tokenVersion;
        }

        await StartAsync(pnr, pnk, resolution, ct);

        while (!ct.IsCancellationRequested)
        {
            lock (_gate)
            {
                if (_tokenVersion != version && _token.Length > 0)
                {
                    return true;
                }
            }

            await Task.Delay(100, ct);
        }

        return false;
    }

    // Bare height sent in the WS payload ("1080p" → "1080")
    private static string _resolutionOf(string quality) =>
        string.IsNullOrWhiteSpace(quality) ? "1080" : quality.TrimEnd('p');

    private int _tokenVersion;

    // Player position updates: heartbeat payload + seek events. Fire-and-forget
    public void ReportPosition(double seconds)
    {
        lock (_gate)
        {
            _position = seconds;
        }
    }

    public void ReportSeek(double seconds)
    {
        ReportPosition(seconds);
        lock (_gate)
        {
            // Too soon: the tick sends one trailing event for the burst
            if (System.Diagnostics.Stopwatch.GetElapsedTime(_lastSeekSent) < SeekEventInterval)
            {
                _seekPending = true;
                return;
            }

            _lastSeekSent = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        SendEvent("seeked", seconds);
    }

    public void ReportPaused(double seconds) => SendEvent("paused", seconds);

    public void ReportResumed(double seconds) => SendEvent("resumed", seconds);

    // The browser player streams these events continuously; silent sessions
    // get dropped by the server after ~30 s, forcing reconnects
    private void SendEvent(string type, double time)
    {
        ClientWebSocket? ws;
        lock (_gate)
        {
            ws = _ws;
        }

        if (ws is not { State: WebSocketState.Open })
        {
            return;
        }

        try
        {
            var payload = Encoding.UTF8.GetBytes(
                $"{{\"type\":\"{type}\",\"current_time\":{(int)time},\"resolution\":\"{_resolution}\",\"track_id\":\"1\",\"speed\":1,\"subtitle\":0,\"ts\":{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}}}");
            _ = ws.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch
        {
            // a dead socket is the reconnect loop's problem
        }
    }

    private Task RestartAsync(string pnr, string pnk, CancellationToken ct)
    {
        var oldCts = _cts;
        var oldWs = _ws;
        _cts = new CancellationTokenSource();
        _pnr = pnr;
        _pnk = pnk;
        _ws = null;
        // The loop owns its keys and cancel token: a replaced loop must die
        // with its socket, not reconnect with the new session's key (4002)
        var loopToken = _cts.Token;
        var loopId = ++_loopId;
        _loop = Task.Run(() => SessionLoopAsync(pnr, pnk, loopId, loopToken));
        return Task.Run(async () =>
        {
            try
            {
                oldCts?.Cancel();
                if (oldWs is { State: WebSocketState.Open or WebSocketState.CloseSent })
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await oldWs.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
                }
            }
            catch
            {
                // old socket already gone
            }
            finally
            {
                oldWs?.Dispose();
            }
        });
    }

    // One session lifetime: connect → playback_start → read frames; reconnects
    // on drops with the same sid (the browser player does the same), the token
    // expires with the connection
    // A replaced loop stops on this check alone: token cancellation is not
    // reliable once the socket is closing from another thread
    private bool IsCurrentLoop(int loopId)
    {
        lock (_gate)
        {
            return loopId == _loopId;
        }
    }

    private async Task SessionLoopAsync(string pnr, string pnk, int loopId, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && IsCurrentLoop(loopId))
        {
            ClientWebSocket? ws = null;
            WebSocketCloseStatus? closeCode = null;
            try
            {
                ws = new ClientWebSocket();
                lock (_gate)
                {
                    _ws = ws;
                }
                var uri = new Uri($"{pnr}?sid={Uri.EscapeDataString(pnk)}&v=2.1&t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(10));
                await ws.ConnectAsync(uri, connectCts.Token);
                Serilog.Log.Information("Онлайн-кинотеатр: alloha WS-сессия открыта (попытка {N}).", _reconnects + 1);

                // playback_start with plausible values unlocks the token push;
                // empty resolution/track_id gets the session closed (4003)
                var hello = Encoding.UTF8.GetBytes(
                    $"{{\"type\":\"playback_start\",\"current_time\":0,\"resolution\":\"{_resolution}\",\"track_id\":\"1\",\"speed\":1,\"subtitle\":-1,\"ts\":{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}}}");
                await ws.SendAsync(hello, WebSocketMessageType.Text, true, ct);

                // heartbeat: the browser player keeps the session warm with
                // periodic playback_start events — silent sockets get closed
                var ticks = 0;
                using var beat = new Timer(_ =>
                {
                    if (++ticks % HeartbeatSeconds == 0)
                    {
                        SendEvent("playback_start", _position);
                    }

                    bool trailing;
                    lock (_gate)
                    {
                        trailing = _seekPending;
                        _seekPending = false;
                        if (trailing)
                        {
                            _lastSeekSent = System.Diagnostics.Stopwatch.GetTimestamp();
                        }
                    }

                    if (trailing)
                    {
                        SendEvent("seeked", _position);
                    }
                }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

                var buffer = new byte[8192];
                while (!ct.IsCancellationRequested && IsCurrentLoop(loopId) && ws.State == WebSocketState.Open)
                {
                    var result = await ws.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        closeCode = result.CloseStatus;
                        Serilog.Log.Information("Онлайн-кинотеатр: alloha WS закрыт сервером (код {Code}).",
                            result.CloseStatus);
                        break;
                    }

                    var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    var hash = ExtractEdgeHash(text);
                    if (hash != null)
                    {
                        lock (_gate)
                        {
                            // A replaced loop must not overwrite the live token
                            if (!ReferenceEquals(_ws, ws))
                            {
                                break;
                            }

                            _token = hash;
                            _tokenVersion++;
                            _throttledCloses = 0;
                        }

                        Serilog.Log.Information("Онлайн-кинотеатр: alloha CDN-токен обновлён ({Prefix}…).",
                            hash[..Math.Min(8, hash.Length)]);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "Онлайн-кинотеатр: alloha WS-сессия прервана.");
            }
            finally
            {
                ws?.Dispose();
            }

            if (ct.IsCancellationRequested || !IsCurrentLoop(loopId))
            {
                return;
            }

            _reconnects++;
            var delay = TimeSpan.FromSeconds(Math.Min(5 * _reconnects, 30));
            if (closeCode != null && (int)closeCode == ThrottledCloseCode)
            {
                var seconds = Math.Min(ThrottleBackoffStart.TotalSeconds * Math.Pow(2, _throttledCloses++),
                    ThrottleBackoffMax.TotalSeconds);
                delay = TimeSpan.FromSeconds(seconds);
                Serilog.Log.Information(
                    "Онлайн-кинотеатр: alloha WS-сессия отклонена ({Code}) — переподключение через {Sec:F0} с.",
                    ThrottledCloseCode, seconds);
            }

            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // config_update frame body: {"type":"config_update","edge_hash":"…","ttl":120,…}
    private static string? ExtractEdgeHash(string json)
    {
        if (!json.Contains("\"config_update\"", StringComparison.Ordinal))
        {
            return null;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            json, "\"edge_hash\"\\s*:\\s*\"([0-9a-f]{8,64})\"");
        return match.Success ? match.Groups[1].Value : null;
    }

    public void Dispose()
    {
        try
        {
            _cts?.Cancel();
        }
        catch
        {
        }
    }
}
