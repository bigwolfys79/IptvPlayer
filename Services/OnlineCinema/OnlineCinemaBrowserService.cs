using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;

namespace IptvPlayer.Services;

// Hidden WebView2 host for online-cinema sites: persistent profile (keeps cf_clearance),
// off-screen window, api/playlist/load interception. All public methods must be called
// on the UI thread — the WebView2 control requires it.
public class OnlineCinemaBrowserService : IDisposable
{
    private static readonly Regex ChallengeTitleRegex =
        new(@"just a moment|один момент|attention required", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private Window? _window;
    private WebView2? _webView;
    private CoreWebView2? _core;

    public class StreamHit
    {
        public string Url { get; set; } = string.Empty;

        public string Body { get; set; } = string.Empty;

        // Request headers the player sent (userplay session tokens:
        // Accepts-Controls + Authorizations) — the CDN 403s without them
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly object _playlistGate = new();
    private readonly List<StreamHit> _streamHits = new();

    public bool IsInitialized => _core != null;

    public async Task InitializeAsync()
    {
        if (_core != null)
        {
            return;
        }

        _window = new Window { Title = "IptvPlayer" };
        _window.AppWindow.IsShownInSwitchers = false;
        // Large offscreen viewport: players cap quality to the player size
        // (hls.js capLevelToPlayerSize) — a small window pins the stream low
        _window.AppWindow.Resize(new SizeInt32(3840, 2160));
        var grid = new Grid();
        _webView = new WebView2();
        grid.Children.Add(_webView);
        _window.Content = grid;

        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "IptvPlayer", "WebView2");
        var options = new CoreWebView2EnvironmentOptions
        {
            // Chromium bridge for CDNs that whitelist browser TLS only: the
            // bridge page fetches stream data cross-origin (stravers origin →
            // userplay/reserve-stream), so same-origin policy must not block it.
            // SmartScreen flags pirate streaming CDNs with ERR_BLOCKED_BY_CLIENT
            // and kills the player session — disabled, this WebView2 is
            // app-private and serves nothing else
            AdditionalBrowserArguments =
                "--disable-web-security --disable-site-isolation-trust --disable-features=msSmartScreenProtection,SmartScreen"
        };
        var env = await CoreWebView2Environment.CreateWithOptionsAsync(
            null, userDataFolder, options);
        await _webView.EnsureCoreWebView2Async(env);
        _core = _webView.CoreWebView2;
        _core.WebMessageReceived += OnWebMessageReceived;
        await _core.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript);

        // Diagnostics: trace embed-related traffic (embed iframes, playlist api, streams)
        _core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        _core.WebResourceRequested += OnWebResourceRequested;
        _core.WebResourceResponseReceived += OnWebResourceResponseReceived;

        _window.Activate();
        MoveOffScreen();
        HideFromTaskbar();
    }

    private void MoveOffScreen()
    {
        _window?.AppWindow.Move(new PointInt32(-32000, 0));
    }

    // WS_EX_TOOLWINDOW removes the taskbar button — the whole browsing session
    // must stay invisible to the user
    private void HideFromTaskbar()
    {
        if (_window == null)
        {
            return;
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW);
    }

    // Trusted mouse click at CSS viewport coordinates via the DevTools protocol —
    // the same mechanism Playwright uses. No window visibility, no cursor
    // movement: the browser window stays off-screen and hidden from the taskbar
    public async Task ClickAtAsync(double cssX, double cssY)
    {
        if (_core == null)
        {
            throw new InvalidOperationException("Browser is not initialized");
        }

        var x = cssX.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var y = cssY.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
            $"{{\"type\":\"mousePressed\",\"x\":{x},\"y\":{y},\"button\":\"left\",\"clickCount\":1}}");
        await Task.Delay(60);
        await _core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
            $"{{\"type\":\"mouseReleased\",\"x\":{x},\"y\":{y},\"button\":\"left\",\"clickCount\":1}}");
    }

    // Navigate and wait for load; waits out the Cloudflare challenge silently
    // (no window surfacing — the whole session stays invisible). A challenge
    // that does not clear on its own fails the navigation
    public async Task<bool> NavigateAsync(string url, CancellationToken ct = default)
    {
        // The browser can be disposed concurrently (stream resolved ->
        // ShutdownAsync) while this navigation is awaiting — a field read
        // after the await would NRE, so everything goes through the local
        var core = _core;
        if (core == null)
        {
            throw new InvalidOperationException("Browser is not initialized");
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorStatus = Microsoft.Web.WebView2.Core.CoreWebView2WebErrorStatus.Unknown;
        void Handler(object? s, CoreWebView2NavigationCompletedEventArgs e)
        {
            errorStatus = e.WebErrorStatus;
            tcs.TrySetResult(e.IsSuccess);
        }
        core.NavigationCompleted += Handler;
        try
        {
            core.Navigate(url);
            var loaded = await tcs.Task.WaitAsync(TimeSpan.FromMinutes(2), ct);
            if (!loaded)
            {
                string? landed = null;
                try
                {
                    landed = await RunScriptAsync("location.href + ' | ' + document.title", ct);
                }
                catch (Exception)
                {
                    // error page may block scripts too — the status line is enough
                }

                Serilog.Log.Information(
                    "Скрытый браузер: навигация не удалась ({Url}): {Error} | попал: {Landed}", url, errorStatus, landed);
                return false;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Information(ex, "Скрытый браузер: навигация не удалась: {Url}", url);
            return false;
        }
        finally
        {
            core.NavigationCompleted -= Handler;
        }

        return await WaitForChallengeAsync(ct);
    }

    // Executes a script in EVERY frame context (main + iframes) and returns
    // "origin: value" lines for the frames that produced one. The allplay
    // settings menu lives in the stravers iframe — cross-origin from the top
    public async Task<List<string>> RunScriptInAllFramesAsync(string script, CancellationToken ct = default)
    {
        var core = _core;
        if (core == null)
        {
            throw new InvalidOperationException("Browser is not initialized");
        }

        if (!_runtimeEnabled)
        {
            await core.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
            _runtimeEnabled = true;
        }

        var results = new List<string>();
        var frameIds = new List<string>();
        try
        {
            var treeJson = await core.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}").AsTask(ct);
            using var tree = JsonDocument.Parse(treeJson);
            CollectFrameIds(tree.RootElement.GetProperty("frameTree"), frameIds);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Скрытый браузер: дерево фреймов не получено.");
        }

        foreach (var frameId in frameIds)
        {
            try
            {
                var worldJson = await core.CallDevToolsProtocolMethodAsync("Page.createIsolatedWorld",
                    JsonSerializer.Serialize(new { frameId })).AsTask(ct);
                using var world = JsonDocument.Parse(worldJson);
                var contextId = world.RootElement.GetProperty("executionContextId").GetInt32();

                var args = JsonSerializer.Serialize(new
                {
                    expression = script,
                    contextId,
                    returnByValue = true,
                    awaitPromise = false
                });
                var json = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", args).AsTask(ct);
                using var doc = JsonDocument.Parse(json);
                var value = doc.RootElement.GetProperty("result").TryGetProperty("value", out var v)
                    ? v.ToString()
                    : null;
                if (!string.IsNullOrEmpty(value) && value != "null" && value != "0" && value != "false")
                {
                    results.Add($"frame{frameIds.IndexOf(frameId)}: {value}");
                }
            }
            catch (Exception)
            {
                // one dead frame must not kill the sweep
            }
        }

        return results;
    }

    private static void CollectFrameIds(JsonElement node, List<string> ids)
    {
        if (node.TryGetProperty("frame", out var frame) && frame.TryGetProperty("id", out var id))
        {
            ids.Add(id.GetString() ?? string.Empty);
        }

        if (node.TryGetProperty("childFrames", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
            {
                CollectFrameIds(child, ids);
            }
        }
    }

    // Extra HTTP headers for every request of the session (CDP) — the
    // stravers embed refuses a top-level navigation without its embedder's
    // Referer, with the header it loads exactly like inside the kinobox page
    private bool _networkEnabled;

    // CDP frame sweep (Page.getFrameTree → isolated worlds) — the allplay
    // quality menu lives inside a cross-origin iframe the top-page script
    // cannot reach, so menu scripts run per-frame
    private bool _runtimeEnabled;

    public async Task SetExtraHeadersAsync(Dictionary<string, string> headers)
    {
        var core = _core;
        if (core == null)
        {
            throw new InvalidOperationException("Browser is not initialized");
        }

        if (!_networkEnabled)
        {
            await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
            _networkEnabled = true;
        }

        var json = JsonSerializer.Serialize(new { headers });
        await core.CallDevToolsProtocolMethodAsync("Network.setExtraHTTPHeaders", json);
    }

    private async Task<bool> WaitForChallengeAsync(CancellationToken ct)
    {
        if (_core == null)
        {
            return false;
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var title = await RunScriptAsync("document.title") ?? string.Empty;
            if (!ChallengeTitleRegex.IsMatch(title))
            {
                return true;
            }

            await Task.Delay(2000, ct).ConfigureAwait(true);
        }

        return false;
    }

    // Executes JS and returns the scalar/string result (ExecuteScriptAsync JSON-decoded)
    public async Task<string?> RunScriptAsync(string script, CancellationToken ct = default)
    {
        if (_core == null)
        {
            throw new InvalidOperationException("Browser is not initialized");
        }

        var json = await _core.ExecuteScriptAsync(script).AsTask(ct);
        return JsonSerializer.Deserialize<string>(json);
    }

    // Chromium-TLS bridge: CDNs that filter non-browser TLS (userplay JA3
    // whitelist) reject curl/.NET outright while the same URL fetches 200
    // from a Chromium context. The helper page must already sit on the
    // target origin (stravers); forbidden headers (Origin/Referer/UA) are
    // supplied by the browser itself, the rest ride in the fetch init
    // Pending cdnbridge results: the page posts back asynchronously, the
    // correlation id matches the call
    private readonly object _bridgeGate = new();
    private readonly Dictionary<string, TaskCompletionSource<byte[]?>> _bridgePending =
        new(StringComparer.Ordinal);

    public async Task<byte[]?> BridgeFetchAsync(
        string url, Dictionary<string, string> headers, CancellationToken ct = default,
        string? method = null, string? body = null)
    {
        if (_core == null)
        {
            return null;
        }

        // WebView2 is single-threaded (UI); the proxy calls this from socket
        // threads — marshal the whole fetch onto the window's dispatcher
        var outer = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatched = _window?.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                outer.TrySetResult(await BridgeFetchCoreAsync(url, headers, ct, method, body));
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Bridge: ошибка моста для {Host}.", new Uri(url).Host);
                outer.TrySetResult(null);
            }
        }) == true;

        if (!dispatched)
        {
            Serilog.Log.Warning("Bridge: DispatcherQueue недоступен для {Host}.", new Uri(url).Host);
            return null;
        }

        return await outer.Task.WaitAsync(TimeSpan.FromSeconds(40), ct);
    }

    // UI-thread side: trigger the page fetch and await the postMessage reply
    private async Task<byte[]?> BridgeFetchCoreAsync(
        string url, Dictionary<string, string> headers, CancellationToken ct,
        string? method = null, string? body = null)
    {
        var core = _core;
        if (core == null)
        {
            return null;
        }

        var safeHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Referer", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Range", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                continue; // browser-managed
            }

            safeHeaders[name] = value;
        }

        // Trigger-only call: the page fetches and posts the result back via
        // chrome.webview.postMessage; ExecuteScriptAsync's promise return is
        // unreliable on pages with patched fetch
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_bridgeGate)
        {
            _bridgePending[id] = tcs;
        }

        var init = body == null && method is null or "GET"
            ? "{}"
            : JsonSerializer.Serialize(new { method = method ?? "POST", body });
        var trigger = "window.__cdnBridgeFetch && window.__cdnBridgeFetch(" +
                      JsonSerializer.Serialize(url) + "," +
                      JsonSerializer.Serialize(safeHeaders) + "," +
                      JsonSerializer.Serialize(id) + "," +
                      JsonSerializer.Serialize(init) + ")";
        await core.ExecuteScriptAsync(trigger).AsTask(ct);

        using var timeoutReg = ct.Register(() =>
        {
            lock (_bridgeGate)
            {
                _bridgePending.Remove(id);
            }

            tcs.TrySetResult(null);
        });

        return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
    }

    // Executes JS returning an object and deserializes it once
    public async Task<JsonElement> RunScriptJsonAsync(string script, CancellationToken ct = default)
    {
        if (_core == null)
        {
            throw new InvalidOperationException("Browser is not initialized");
        }

        var json = await _core.ExecuteScriptAsync(script).AsTask(ct);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public void ClearPlaylistResponses()
    {
        lock (_playlistGate)
        {
            _streamHits.Clear();
        }
    }

    // Waits for the first stream hit collected since ClearPlaylistResponses.
    // Hits come from the bridge: any response whose body mentions m3u8, plus the
    // classic api/playlist/load JSON — covers all embed providers
    public async Task<StreamHit?> WaitForStreamHitAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            StreamHit? hit;
            lock (_playlistGate)
            {
                hit = _streamHits.Count > 0 ? _streamHits[0] : null;
                if (hit != null)
                {
                    _streamHits.RemoveAt(0);
                }
            }

            if (hit != null)
            {
                return hit;
            }

            await Task.Delay(500, ct).ConfigureAwait(true);
        }

        return null;
    }

    // CDN segment hosts are excluded — embed providers and their api matter
    private static bool IsInterestingUrl(string url) =>
        url.Contains("cinemar", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("nextembed", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("m3u8", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("playlist", StringComparison.OrdinalIgnoreCase);

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var url = e.Request?.Uri ?? string.Empty;
        if (IsInterestingUrl(url))
        {
            Serilog.Log.Information("Онлайн-кинотеатр [req]: {Url}", url);
        }
    }

    // Browser-level interception: reads api/playlist/json and m3u8 responses from
    // ALL frames. The in-page fetch/XHR bridge does not fire inside cross-origin
    // iframes (verified live), so this is the reliable capture path
    private async void OnWebResourceResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        try
        {
            var url = e.Request?.Uri ?? string.Empty;
            var response = e.Response;
            if (response == null)
            {
                return;
            }

            var contentType = GetHeader(response.Headers, "content-type");
            var interesting = url.Contains("m3u8", StringComparison.OrdinalIgnoreCase) ||
                              url.Contains("playlist", StringComparison.OrdinalIgnoreCase) ||
                              (contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) ?? false) ||
                              (contentType?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ?? false);
            if (!interesting)
            {
                return;
            }

            using var content = await response.GetContentAsync();
            if (content == null)
            {
                return;
            }

            using var stream = content.AsStreamForRead();
            // Full body up to a cap — a single ReadAsync may return a partial chunk,
            // and a truncated JSON is unparseable
            var buffer = new byte[512 * 1024];
            var total = 0;
            int read;
            while (total < buffer.Length &&
                   (read = await stream.ReadAsync(buffer, total, buffer.Length - total)) > 0)
            {
                total += read;
            }

            var body = System.Text.Encoding.UTF8.GetString(buffer, 0, total);
            if (body.Contains("m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var hit = new StreamHit { Url = url, Body = body };
                // Request headers carry the userplay session tokens
                // (Accepts-Controls + Authorizations) — keep them so the proxy
                // can replay the request outside the browser
                if (e.Request != null)
                {
                    foreach (var name in new[] { "Accepts-Controls", "Authorizations", "Origin", "Referer" })
                    {
                        try
                        {
                            var value = e.Request.Headers.GetHeader(name);
                            if (!string.IsNullOrEmpty(value))
                            {
                                hit.Headers[name] = value;
                            }
                        }
                        catch (Exception)
                        {
                            // absent header — fine
                        }
                    }
                }

                lock (_playlistGate)
                {
                    _streamHits.Add(hit);
                }

                Serilog.Log.Information("Онлайн-кинотеатр [hit]: {Url}", url);
            }
        }
        catch (Exception)
        {
            // Diagnostics/capture only — response read failures are not fatal
        }
    }

    private static string? GetHeader(CoreWebView2HttpResponseHeaders? headers, string name)
    {
        if (headers == null)
        {
            return null;
        }

        foreach (var pair in headers)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var type) &&
                type.GetString() == "cdnbridge")
            {
                var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                TaskCompletionSource<byte[]?>? tcs;
                lock (_bridgeGate)
                {
                    if (_bridgePending.TryGetValue(id, out tcs))
                    {
                        _bridgePending.Remove(id);
                    }
                }

                if (tcs == null)
                {
                    return;
                }

                if (root.TryGetProperty("err", out var errEl))
                {
                    Serilog.Log.Warning("Bridge: fetch ошибка {Err}.",
                        errEl.GetString() ?? "?");
                    tcs.TrySetResult(null);
                }
                else if (root.TryGetProperty("status", out var stEl) && stEl.GetInt32() is not (200 or 206))
                {
                    Serilog.Log.Warning("Bridge: CDN ответил {Status}.", stEl.GetInt32());
                    tcs.TrySetResult(null);
                }
                else if (root.TryGetProperty("b64", out var b64El) &&
                         b64El.GetString() is { Length: > 0 } b64)
                {
                    tcs.TrySetResult(Convert.FromBase64String(b64));
                }
                else
                {
                    // Incomplete/stray message — keep waiting for the real
                    // result, do not resolve the call silently
                }

                return;
            }

            if (root.TryGetProperty("type", out var type2) &&
                type2.GetString() == "stream" &&
                root.TryGetProperty("url", out var url))
            {
                var hit = new StreamHit
                {
                    Url = url.GetString() ?? string.Empty,
                    Body = root.TryGetProperty("body", out var body) ? body.GetString() ?? string.Empty : string.Empty
                };
                lock (_playlistGate)
                {
                    _streamHits.Add(hit);
                }
            }
        }
        catch (JsonException)
        {
            // Non-bridge messages are ignored
        }
    }

    // Injected into every document/frame before page scripts run: wraps fetch and
    // XMLHttpRequest so any response that carries an m3u8 (its URL plus a body
    // snippet) reaches us via postMessage — provider-agnostic stream detection
    private const string BridgeScript = @"
(function () {
    if (window.__iptvBridge) return;
    window.__iptvBridge = true;
    var post = function (url, body) {
        try { window.chrome.webview.postMessage({ type: 'stream', url: String(url), body: String(body).slice(0, 400) }); } catch (e) {}
    };
    var isPlaylist = function (u) { return String(u).indexOf('api/playlist/load') !== -1; };
    var looksLikeStream = function (t) { return t && t.indexOf('m3u8') !== -1; };
    var of = window.fetch;
    if (of) {
        window.fetch = function () {
            var p = of.apply(this, arguments);
            try {
                var u = arguments[0];
                u = u && (typeof u === 'string' ? u : u.url);
                p.then(function (r) {
                    r.clone().text().then(function (t) {
                        if (looksLikeStream(t) || isPlaylist(u)) post(u, t);
                    }).catch(function () {});
                }).catch(function () {});
            } catch (e) {}
            return p;
        };
    }
    var oo = XMLHttpRequest.prototype.open;
    var os = XMLHttpRequest.prototype.send;
    XMLHttpRequest.prototype.open = function (m, u) { this.__iptvUrl = u; return oo.apply(this, arguments); };
    XMLHttpRequest.prototype.send = function () {
        var xhr = this;
        xhr.addEventListener('load', function () {
            try {
                var t = xhr.responseText;
                if ((t && looksLikeStream(t)) || isPlaylist(xhr.__iptvUrl)) post(xhr.__iptvUrl, t);
            } catch (e) {}
        });
        return os.apply(this, arguments);
    };
    window.__cdnBridgeFetch = function (url, headers, id, init) {
        var opts = Object.assign({ credentials: 'omit', headers: headers }, JSON.parse(init || '{}'));
        fetch(url, opts)
            .then(function (r) {
                if (!r.ok) { window.chrome.webview.postMessage({ type: 'cdnbridge', id: id, status: r.status }); return; }
                return r.arrayBuffer().then(function (b) {
                    var u8 = new Uint8Array(b); var s = ''; var C = 0x8000;
                    for (var i = 0; i < u8.length; i += C) s += String.fromCharCode.apply(null, u8.subarray(i, i + C));
                    window.chrome.webview.postMessage({ type: 'cdnbridge', id: id, status: r.status, b64: btoa(s) });
                });
            })
            .catch(function (e) { window.chrome.webview.postMessage({ type: 'cdnbridge', id: id, err: String(e).slice(0, 150) }); });
    };
})();";

    public void Dispose()
    {
        if (_core != null)
        {
            _core.WebMessageReceived -= OnWebMessageReceived;
        }

        _window?.Close();
        _core = null;
        _webView = null;
        _window = null;
    }

    // Full shutdown after the stream is resolved: the site player inside the
    // hidden browser must not keep running (audio/decode) while the real
    // playback goes through FFmpeg. about:blank stops the media immediately,
    // the short delay lets the navigation land before the window closes; the
    // on-disk profile (cf_clearance) survives, so the next fallback re-inits
    // with the same session
    public async Task ShutdownAsync()
    {
        if (_core == null)
        {
            return;
        }

        Serilog.Log.Information("Онлайн-кинотеатр: закрытие скрытого браузера после резолва потока.");
        try
        {
            _core.Navigate("about:blank");
            await Task.Delay(300).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Best-effort media stop — the window close below is the hard stop
        }

        Dispose();
    }


    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
}
