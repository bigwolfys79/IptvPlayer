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

    public static AllohaSession Instance { get; } = new();

    // Snapshot for the proxy: the session headers set of the moment
    public (string AcceptsControls, string Authorizations) Headers =>
        (_token, StraversClient.GuardToken);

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
            if (IsLive && _pnr == pnr && _pnk == pnk)
            {
                return Task.CompletedTask; // same session already running
            }
        }

        return RestartAsync(pnr, pnk, ct);
    }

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
        _loop = Task.Run(() => SessionLoopAsync(ct));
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
                oldCts?.Dispose();
            }
        });
    }

    // One session lifetime: connect → playback_start → read frames; reconnects
    // on drops with the same sid (the browser player does the same), the token
    // expires with the connection
    private async Task SessionLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            ClientWebSocket? ws = null;
            try
            {
                ws = new ClientWebSocket();
                _ws = ws;
                var uri = new Uri($"{_pnr}?sid={Uri.EscapeDataString(_pnk)}&v=2.1&t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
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
                using var beat = new Timer(
                    _ => SendEvent("playback_start", _position),
                    null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));

                var buffer = new byte[8192];
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var result = await ws.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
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
                            _token = hash;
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

            if (ct.IsCancellationRequested)
            {
                return;
            }

            _reconnects++;
            var delay = TimeSpan.FromSeconds(Math.Min(5 * _reconnects, 30));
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
