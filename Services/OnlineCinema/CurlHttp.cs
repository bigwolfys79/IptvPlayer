using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IptvPlayer.Services;

public class CurlResult
{
    public int Status { get; init; }

    public string Body { get; init; } = string.Empty;

    // Response headers captured by the -D dump (empty unless requested)
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>();
}


// HTTP engine backed by the system curl.exe (ships with Windows 10 1803+):
// Cloudflare scores the .NET TLS fingerprint (SChannel) as a bot and challenges
// those requests, while curl's TLS passes — verified live.
// Fully async so the UI thread never blocks on WaitForExit. No shell is
// involved: every token goes through ArgumentList; POST bodies are piped via
// stdin ("--data-binary @-").
public static class CurlHttp
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36 Edg/158.0.0.0";

    // Client hints browsers always send — targets started rejecting requests
    // without them (stravers /bnsi answers a fake 404)
    private static readonly string[] ClientHints =
    {
        "sec-ch-ua: \"Chromium\";v=\"158\", \"Not.A/Brand\";v=\"24\", \"Microsoft Edge\";v=\"158\"",
        "sec-ch-ua-mobile: ?0",
        "sec-ch-ua-platform: \"Windows\"",
    };

    private static Task<bool>? _available;

    public static Task<bool> GetAvailabilityAsync() =>
        _available ??= Task.Run(() =>
        {
            try
            {
                using var probe = new Process { StartInfo = BuildStartInfo("--version", postBody: false) };
                probe.Start();
                probe.WaitForExit(5000);
                return probe.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        });

    public static async Task<CurlResult?> GetAsync(string url, string? referer, bool iframe, CancellationToken ct = default,
        string? cookieJar = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var headers = iframe
            ? new[]
            {
                $"Referer: {referer}", "Sec-Fetch-Dest: iframe", "Sec-Fetch-Mode: navigate",
                "Sec-Fetch-Site: cross-site"
            }
            : new[]
            {
                "Accept: text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
                "Accept-Language: ru-RU,ru;q=0.9", $"Referer: {referer}",
                "Upgrade-Insecure-Requests: 1", "Sec-Fetch-Dest: document", "Sec-Fetch-Mode: navigate",
                "Sec-Fetch-Site: same-origin", "Sec-Fetch-User: ?1"
            };

        return await RunAsync(url, headers, null, ct);
    }

    public static async Task<CurlResult?> PostJsonAsync(string url, string jsonBody, string referer, string origin,
        CancellationToken ct = default, IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var headers = new List<string>
        {
            "Accept: application/json, text/plain, */*", $"Referer: {referer}", $"Origin: {origin}"
        };
        // GraphQL endpoints answer "Not Found" to a JSON body without it
        if (!string.IsNullOrEmpty(jsonBody) && jsonBody.TrimStart().StartsWith('{'))
        {
            headers.Add("Content-Type: application/json");
        }

        if (extraHeaders != null)
        {
            headers.AddRange(extraHeaders.Select(kv => $"{kv.Key}: {kv.Value}"));
        }

        return await RunAsync(url, [.. headers], jsonBody, ct);
    }

    // Form-urlencoded AJAX POST (DLE lightsearch: q=<query>); extraHeaders
    // carry per-API auth tokens, captureHeaders reads the response headers
    public static async Task<CurlResult?> PostFormAsync(string url, string formBody, string referer, string origin,
        CancellationToken ct = default, string? cookieJar = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null, bool captureHeaders = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var headers = new List<string>
        {
            "Accept: text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
            "Content-Type: application/x-www-form-urlencoded; charset=UTF-8",
            $"Referer: {referer}", $"Origin: {origin}"
        };
        if (extraHeaders != null)
        {
            headers.AddRange(extraHeaders.Select(kv => $"{kv.Key}: {kv.Value}"));
        }

        return await RunAsync(url, [.. headers], formBody, ct, cookieJar, captureHeaders);
    }

    // Per-host cookie store: DLE keeps the year filter / sort order in the
    // PHP session, so every request to the site must carry the same session
    // cookie — a jar file races between parallel curl processes
    private static readonly object CookieGate = new();
    private static readonly Dictionary<string, Dictionary<string, string>> HostCookies =
        new(StringComparer.OrdinalIgnoreCase);

    private static string? BuildCookieHeader(string host)
    {
        lock (CookieGate)
        {
            if (!HostCookies.TryGetValue(host, out var cookies) || cookies.Count == 0)
            {
                return null;
            }

            return "Cookie: " + string.Join("; ", cookies.Select(kv => kv.Key + "=" + kv.Value));
        }
    }

    private static bool IsSafeCookieToken(string token) =>
        token.Length > 0 &&
        token.All(c => c > 0x20 && c < 0x7F && c != '"' && c != ';' && c != ',' && c != '\\');

    private static void StoreCookies(string host, string headerDumpPath)
    {
        try
        {
            if (!File.Exists(headerDumpPath))
            {
                return;
            }

            var setCookies = File.ReadAllLines(headerDumpPath)
                .Where(l => l.StartsWith("Set-Cookie:", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (setCookies.Count == 0)
            {
                return;
            }

            lock (CookieGate)
            {
                if (!HostCookies.TryGetValue(host, out var cookies))
                {
                    cookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    HostCookies[host] = cookies;
                }

                foreach (var line in setCookies)
                {
                    var pair = line["Set-Cookie:".Length..].Trim();
                    var sep = pair.IndexOf(';');
                    if (sep > 0)
                    {
                        pair = pair[..sep];
                    }

                    var eq = pair.IndexOf('=');
                    if (eq <= 0)
                    {
                        continue;
                    }

                    var name = pair[..eq].Trim();
                    var value = pair[(eq + 1)..].Trim();
                    // Header-injection guard: a cookie name/value must be a
                    // plain token — control characters or separators would
                    // break the "Cookie:" header (argv itself is passed
                    // without shell interpretation)
                    if (IsSafeCookieToken(name) && IsSafeCookieToken(value))
                    {
                        cookies[name] = value;
                    }
                    else
                    {
                        cookies.Remove(name);
                    }
                }
            }
        }
        catch (Exception)
        {
            // cookie capture is best-effort
        }
    }

    private static ProcessStartInfo BuildStartInfo(string url, bool postBody)
    {
        var psi = new ProcessStartInfo("curl.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = postBody
        };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add("--max-time");
        psi.ArgumentList.Add("30");
        psi.ArgumentList.Add("-A");
        psi.ArgumentList.Add(UserAgent);
        psi.ArgumentList.Add("-w");
        psi.ArgumentList.Add("%{http_code}");
        if (postBody)
        {
            psi.ArgumentList.Add("--data-binary");
            psi.ArgumentList.Add("@-");
        }
        psi.ArgumentList.Add(url);
        return psi;
    }

    private static async Task<CurlResult?> RunAsync(string url, string[] headers, string? jsonBody,
        CancellationToken ct, string? cookieJar = null, bool captureHeaders = false)
    {
        try
        {
            var outFile = Path.Combine(Path.GetTempPath(), $"iptv_{Guid.NewGuid():N}.out");
            var psi = BuildStartInfo(url, postBody: jsonBody != null);
            psi.ArgumentList.Insert(psi.ArgumentList.IndexOf("-s") + 1, "-o");
            psi.ArgumentList.Insert(psi.ArgumentList.IndexOf("-o") + 1, outFile);
            foreach (var header in headers)
            {
                psi.ArgumentList.Add("-H");
                psi.ArgumentList.Add(header);
            }

            foreach (var hint in ClientHints)
            {
                psi.ArgumentList.Add("-H");
                psi.ArgumentList.Add(hint);
            }

            string? cookieHeader = Uri.TryCreate(url, UriKind.Absolute, out var requestUri)
                ? BuildCookieHeader(requestUri.Host)
                : null;
            if (cookieHeader != null)
            {
                psi.ArgumentList.Add("-H");
                psi.ArgumentList.Add(cookieHeader);
            }

            var headerDump = Path.Combine(Path.GetTempPath(), $"iptv_{Guid.NewGuid():N}.hdr");
            psi.ArgumentList.Add("-D");
            psi.ArgumentList.Add(headerDump);

            using var process = Process.Start(psi);
            if (process == null)
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(35));
            if (jsonBody != null)
            {
                await process.StandardInput.WriteAsync(jsonBody);
                process.StandardInput.Close();
            }

            var outputTask = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync(timeoutCts.Token);
            var statusText = await outputTask.WaitAsync(timeoutCts.Token);
            var status = int.TryParse(statusText.Trim(), out var code) ? code : 0;

            var body = File.Exists(outFile) ? await File.ReadAllTextAsync(outFile, ct) : string.Empty;
            IReadOnlyDictionary<string, string> responseHeaders = new Dictionary<string, string>();
            if (captureHeaders && File.Exists(headerDump))
            {
                var parsed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in File.ReadAllLines(headerDump))
                {
                    var sep = line.IndexOf(':');
                    if (sep <= 0 || !line[..sep].Trim().All(c => c > 0x20 && c < 0x7F))
                    {
                        continue; // status line / garbage — names only
                    }

                    parsed[line[..sep].Trim()] = line[(sep + 1)..].Trim();
                }

                responseHeaders = parsed;
            }

            if (Uri.TryCreate(url, UriKind.Absolute, out var responseUri))
            {
                StoreCookies(responseUri.Host, headerDump);
            }
            try
            {
                if (File.Exists(outFile))
                {
                    File.Delete(outFile);
                }

                if (File.Exists(headerDump))
                {
                    File.Delete(headerDump);
                }
            }
            catch (IOException)
            {
                // temp cleanup is best-effort
            }

            return new CurlResult { Status = status, Body = body, Headers = responseHeaders };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
