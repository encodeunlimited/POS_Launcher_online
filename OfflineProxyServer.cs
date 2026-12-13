using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace POS_launcher;

/// <summary>
/// Localhost reverse proxy sitting between WebView2 and OnlineUrl.
/// Caches GET responses, fast-fails polling paths when offline, queues checkout
/// POSTs into SQLite with immediate offline receipts, and rewrites cookies/redirects.
/// </summary>
public sealed class OfflineProxyServer : IDisposable
{
    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Transfer-Encoding",
        "Connection",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "TE",
        "Trailers",
        "Upgrade",
        "Content-Encoding",
        "Content-Length",
        "Server",
        "Date"
    };

    private readonly LauncherConfig _config;
    private readonly OfflineStore _store;
    private readonly ConnectivityMonitor _monitor;
    private readonly OfflinePathDetector _pathDetector;
    private readonly Uri _upstreamBaseUri;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private HttpListener? _listener;
    private Task? _acceptTask;
    private string _latestCookieHeader = "";
    private bool _disposed;

    public int ActualPort { get; private set; }
    public string LocalBaseUrl { get; private set; } = "";
    public string LatestCookieHeader => _latestCookieHeader;
    public OfflinePathDetector PathDetector => _pathDetector;

    public event Action<QueuedTransaction>? TransactionQueued;

    public OfflineProxyServer(LauncherConfig config, OfflineStore store, ConnectivityMonitor monitor)
    {
        _config = config;
        _store = store;
        _monitor = monitor;

        string rawOnline = string.IsNullOrWhiteSpace(config.OnlineUrl)
            ? (config.StartUrl ?? "https://www.example.com/")
            : config.OnlineUrl;

        if (!Uri.TryCreate(rawOnline, UriKind.Absolute, out var uri))
        {
            uri = new Uri("https://www.example.com/");
        }
        _upstreamBaseUri = new Uri(uri.GetLeftPart(UriPartial.Authority));
        _pathDetector = new OfflinePathDetector(_upstreamBaseUri.Host, config, store);

        _latestCookieHeader = _store.GetMeta("latest_cookie") ?? "";

        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public void Start()
    {
        int basePort = _config.OfflineProxyPort > 0 ? _config.OfflineProxyPort : 18080;
        Exception? lastError = null;

        for (int offset = 0; offset <= 10; offset++)
        {
            int candidate = basePort + offset;
            var listener = new HttpListener();
            string prefix = $"http://127.0.0.1:{candidate}/";
            listener.Prefixes.Add(prefix);
            try
            {
                listener.Start();
                _listener = listener;
                ActualPort = candidate;
                LocalBaseUrl = prefix;
                _acceptTask = Task.Run(AcceptLoopAsync);
                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
                try { listener.Close(); } catch { }
            }
        }

        throw new InvalidOperationException(
            $"Failed to bind local offline proxy on 127.0.0.1:{basePort}-{basePort + 10}. {lastError?.Message}",
            lastError);
    }

    public string GetEffectiveStartUrlForWebView()
    {
        string rawOnline = string.IsNullOrWhiteSpace(_config.OnlineUrl)
            ? (_config.StartUrl ?? "/")
            : _config.OnlineUrl;

        if (Uri.TryCreate(rawOnline, UriKind.Absolute, out var onlineUri))
        {
            string pathAndQuery = onlineUri.PathAndQuery;
            if (string.IsNullOrWhiteSpace(pathAndQuery)) pathAndQuery = "/";
            return LocalBaseUrl.TrimEnd('/') + pathAndQuery;
        }
        return LocalBaseUrl;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested && _listener != null && _listener.IsListening)
        {
            HttpListenerContext? ctx = null;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (_cts.IsCancellationRequested) break;
                continue;
            }

            if (ctx != null)
            {
                _ = Task.Run(() => HandleContextSafeAsync(ctx));
            }
        }
    }

    private async Task HandleContextSafeAsync(HttpListenerContext ctx)
    {
        try
        {
            await HandleRequestAsync(ctx);
        }
        catch (Exception ex)
        {
            try
            {
                if (ctx.Response.OutputStream.CanWrite)
                {
                    await WriteTextResponseAsync(ctx.Response, 502, "text/plain; charset=utf-8",
                        $"Proxy error: {ex.Message}", isHead: false);
                }
            }
            catch { }
        }
        finally
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;

        string method = req.HttpMethod.ToUpperInvariant();
        string pathAndQuery = req.RawUrl ?? "/";
        if (!pathAndQuery.StartsWith("/")) pathAndQuery = "/" + pathAndQuery;
        string pathOnly = req.Url?.AbsolutePath ?? "/";

        string? incomingCookie = req.Headers["Cookie"];
        if (!string.IsNullOrWhiteSpace(incomingCookie) &&
            !string.Equals(incomingCookie, _latestCookieHeader, StringComparison.Ordinal))
        {
            _latestCookieHeader = incomingCookie;
            try { _store.SetMeta("latest_cookie", incomingCookie); } catch { }
        }

        if (method == "GET" || method == "HEAD")
        {
            await HandleReadRequestAsync(req, res, method, pathOnly, pathAndQuery);
            return;
        }

        byte[] bodyBytes = await ReadBodyBytesAsync(req);
        string contentType = req.ContentType ?? "application/x-www-form-urlencoded";
        string? acceptHeader = req.Headers["Accept"];
        bool isHtmx = string.Equals(req.Headers["HX-Request"], "true", StringComparison.OrdinalIgnoreCase);

        if (_pathDetector.ShouldIgnorePoll(method, pathOnly))
        {
            if (!_monitor.IsOnline)
            {
                await WriteTextResponseAsync(res, 200, "application/json; charset=utf-8",
                    "{\"ok\":true,\"offline\":true}", isHead: false);
                return;
            }

            if (await TryForwardWriteAsync(req, res, method, pathAndQuery, pathOnly, contentType, bodyBytes,
                Math.Clamp(_config.UpstreamTimeoutSeconds, 2, 15), extraTxId: null))
            {
                return;
            }

            await WriteTextResponseAsync(res, 200, "application/json; charset=utf-8",
                "{\"ok\":true,\"offline\":true}", isHead: false);
            return;
        }

        if (_pathDetector.ShouldQueueWrite(pathOnly))
        {
            string txId = Guid.NewGuid().ToString("N");
            if (_monitor.IsOnline)
            {
                int timeoutSec = Math.Max(8, _config.UpstreamTimeoutSeconds);
                if (await TryForwardWriteAsync(req, res, method, pathAndQuery, pathOnly, contentType, bodyBytes, timeoutSec, txId))
                {
                    return;
                }
            }

            // Offline or upstream unreachable -> durable queue + immediate offline receipt
            string summary = OfflineReceiptRenderer.BuildSummary(pathAndQuery, contentType, bodyBytes);
            var tx = _store.EnqueueTransaction(method, pathAndQuery, contentType, acceptHeader, isHtmx, bodyBytes, summary);
            try { TransactionQueued?.Invoke(tx); } catch { }

            string responseBody = OfflineReceiptRenderer.BuildOfflineResponse(
                tx,
                _config.OfflineAutoPrintReceipt,
                out string respContentType);

            res.Headers["X-Offline-Queued"] = "true";
            res.Headers["X-Offline-Tx-Id"] = tx.ClientTxId;
            await WriteTextResponseAsync(res, 200, respContentType, responseBody, isHead: false);
            return;
        }

        // Non-queued write path (admin edits, login, etc.)
        if (_monitor.IsOnline)
        {
            int timeoutSec = Math.Max(8, _config.UpstreamTimeoutSeconds);
            if (await TryForwardWriteAsync(req, res, method, pathAndQuery, pathOnly, contentType, bodyBytes, timeoutSec, extraTxId: null))
            {
                return;
            }
        }

        bool wantsJson = !isHtmx && (acceptHeader?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true);
        if (wantsJson)
        {
            await WriteTextResponseAsync(res, 503, "application/json; charset=utf-8",
                "{\"success\":false,\"offline\":true,\"message\":\"Internet connection required for this action.\"}",
                isHead: false);
        }
        else
        {
            await WriteTextResponseAsync(res, 503, "text/html; charset=utf-8",
                "<div style=\"padding:16px;font-family:sans-serif;background:#fef2f2;color:#991b1b;border:1px solid #fecaca;border-radius:10px;\">" +
                "<strong>Offline:</strong> Internet connection is required for this action.</div>",
                isHead: false);
        }
    }

    private async Task HandleReadRequestAsync(
        HttpListenerRequest req,
        HttpListenerResponse res,
        string method,
        string pathOnly,
        string pathAndQuery)
    {
        bool isHead = method == "HEAD";
        string cacheKey = "GET " + pathAndQuery;
        bool isPoll = _pathDetector.ShouldIgnorePoll(method, pathOnly);

        if (_monitor.IsOnline)
        {
            int timeoutSec = Math.Clamp(_config.UpstreamTimeoutSeconds, 2, 30);
            try
            {
                using var upReq = BuildUpstreamRequest(req, method, pathAndQuery, bodyBytes: null, contentType: null, extraTxId: null);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

                using var upResp = await _http.SendAsync(upReq, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
                int status = (int)upResp.StatusCode;

                if (status == 502 || status == 503 || status == 504)
                {
                    _monitor.ReportNetworkFailure();
                }
                else
                {
                    _monitor.ReportNetworkSuccess();
                    byte[] respBytes = isHead ? Array.Empty<byte>() : await upResp.Content.ReadAsByteArrayAsync(timeoutCts.Token);
                    string ct = upResp.Content.Headers.ContentType?.ToString() ?? "text/html; charset=utf-8";

                    if (!isHead)
                    {
                        try { _pathDetector.ObserveOnlineResponse(method, pathOnly, status, ct, respBytes, upResp); } catch { }
                    }

                    if (!isHead && status == 200 && respBytes.Length <= 10 * 1024 * 1024)
                    {
                        try { _store.SaveCache(cacheKey, status, ct, respBytes); } catch { }
                    }

                    await CopyUpstreamResponseAsync(upResp, respBytes, res, isHead);
                    return;
                }
            }
            catch
            {
                _monitor.ReportNetworkFailure();
            }
        }

        // Offline fallback
        if (isPoll)
        {
            if (_store.TryGetCache(cacheKey, out _, out string pollCt, out byte[] pollBody))
            {
                res.Headers["X-Offline-Cache"] = "HIT";
                await WriteBytesResponseAsync(res, 200, pollCt, pollBody, isHead);
                return;
            }

            string accept = req.Headers["Accept"] ?? "";
            if (accept.Contains("application/json", StringComparison.OrdinalIgnoreCase))
            {
                await WriteTextResponseAsync(res, 200, "application/json; charset=utf-8", "{}", isHead);
            }
            else
            {
                await WriteTextResponseAsync(res, 200, "text/html; charset=utf-8", "", isHead);
            }
            return;
        }

        if (_store.TryGetCache(cacheKey, out int cachedStatus, out string cachedCt, out byte[] cachedBody))
        {
            res.Headers["X-Offline-Cache"] = "HIT";
            await WriteBytesResponseAsync(res, cachedStatus, cachedCt, cachedBody, isHead);
            return;
        }

        // Also check path without query string if query-specific miss occurs on HTML pages
        if (!string.Equals(pathOnly, pathAndQuery, StringComparison.Ordinal) &&
            _store.TryGetCache("GET " + pathOnly, out int baseStatus, out string baseCt, out byte[] baseBody))
        {
            res.Headers["X-Offline-Cache"] = "HIT-BASE";
            await WriteBytesResponseAsync(res, baseStatus, baseCt, baseBody, isHead);
            return;
        }

        string offlineHtml = $@"<!DOCTYPE html>
<html><head><meta charset=""utf-8""><title>Offline Mode</title></head>
<body style=""margin:0;font-family:system-ui,-apple-system,Segoe UI,sans-serif;background:#0f172a;color:#f8fafc;display:flex;align-items:center;justify-content:center;min-height:100vh;"">
  <div style=""max-width:440px;padding:28px;background:#1e293b;border-radius:16px;border:1px solid #334155;text-align:center;"">
    <div style=""font-size:32px;margin-bottom:10px;"">📡</div>
    <h2 style=""margin:0 0 8px 0;"">Page Not Cached Offline</h2>
    <p style=""color:#cbd5e1;font-size:14px;line-height:1.5;"">
      Internet is currently disconnected and <code>{WebUtility.HtmlEncode(pathAndQuery)}</code> has not been visited while online yet.
    </p>
    <div style=""margin-top:18px;display:flex;gap:10px;justify-content:center;"">
      <button onclick=""location.reload()"" style=""background:#f59e0b;color:#111827;border:none;border-radius:10px;padding:10px 18px;font-weight:700;cursor:pointer;"">Retry</button>
      <button onclick=""history.back()"" style=""background:#334155;color:#f8fafc;border:none;border-radius:10px;padding:10px 18px;font-weight:700;cursor:pointer;"">Go Back</button>
    </div>
  </div>
</body></html>";

        await WriteTextResponseAsync(res, 503, "text/html; charset=utf-8", offlineHtml, isHead);
    }

    private async Task<bool> TryForwardWriteAsync(
        HttpListenerRequest req,
        HttpListenerResponse res,
        string method,
        string pathAndQuery,
        string pathOnly,
        string contentType,
        byte[] bodyBytes,
        int timeoutSeconds,
        string? extraTxId)
    {
        try
        {
            using var upReq = BuildUpstreamRequest(req, method, pathAndQuery, bodyBytes, contentType, extraTxId);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            using var upResp = await _http.SendAsync(upReq, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
            int status = (int)upResp.StatusCode;
            if (status == 502 || status == 503 || status == 504)
            {
                _monitor.ReportNetworkFailure();
                return false;
            }

            _monitor.ReportNetworkSuccess();
            byte[] respBytes = await upResp.Content.ReadAsByteArrayAsync(timeoutCts.Token);
            string respCt = upResp.Content.Headers.ContentType?.ToString() ?? "";
            try { _pathDetector.ObserveOnlineResponse(method, pathOnly, status, respCt, respBytes, upResp); } catch { }
            await CopyUpstreamResponseAsync(upResp, respBytes, res, isHead: false);
            return true;
        }
        catch
        {
            _monitor.ReportNetworkFailure();
            return false;
        }
    }

    private HttpRequestMessage BuildUpstreamRequest(
        HttpListenerRequest req,
        string method,
        string pathAndQuery,
        byte[]? bodyBytes,
        string? contentType,
        string? extraTxId)
    {
        var targetUri = new Uri(_upstreamBaseUri, pathAndQuery);
        var upReq = new HttpRequestMessage(new HttpMethod(method), targetUri);

        string upstreamOrigin = _upstreamBaseUri.GetLeftPart(UriPartial.Authority);

        foreach (string? key in req.Headers.AllKeys)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            if (HopByHopHeaders.Contains(key)) continue;
            if (key.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
            if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;

            string? val = req.Headers[key];
            if (val == null) continue;

            if (key.Equals("Origin", StringComparison.OrdinalIgnoreCase))
            {
                upReq.Headers.TryAddWithoutValidation("Origin", upstreamOrigin);
            }
            else if (key.Equals("Referer", StringComparison.OrdinalIgnoreCase))
            {
                upReq.Headers.TryAddWithoutValidation("Referer", RewriteOriginToUpstream(val, upstreamOrigin));
            }
            else
            {
                upReq.Headers.TryAddWithoutValidation(key, val);
            }
        }

        if (!string.IsNullOrWhiteSpace(extraTxId))
        {
            upReq.Headers.TryAddWithoutValidation("X-Offline-Tx-Id", extraTxId);
        }

        if (bodyBytes != null)
        {
            var content = new ByteArrayContent(bodyBytes);
            if (!string.IsNullOrWhiteSpace(contentType))
            {
                content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
            upReq.Content = content;
        }

        return upReq;
    }

    private async Task CopyUpstreamResponseAsync(
        HttpResponseMessage upResp,
        byte[] respBytes,
        HttpListenerResponse res,
        bool isHead)
    {
        res.StatusCode = (int)upResp.StatusCode;

        foreach (var header in upResp.Headers)
        {
            if (HopByHopHeaders.Contains(header.Key)) continue;

            if (header.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var rawCookie in header.Value)
                {
                    string rewritten = RewriteSetCookieForLocalhost(rawCookie);
                    res.Headers.Add("Set-Cookie", rewritten);
                }
            }
            else if (header.Key.Equals("Location", StringComparison.OrdinalIgnoreCase))
            {
                string? loc = header.Value.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(loc))
                {
                    res.Headers["Location"] = RewriteLocationToLocalhost(loc);
                }
            }
            else
            {
                res.Headers[header.Key] = string.Join(", ", header.Value);
            }
        }

        foreach (var header in upResp.Content.Headers)
        {
            if (HopByHopHeaders.Contains(header.Key)) continue;
            if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                res.ContentType = string.Join(", ", header.Value);
            }
            else
            {
                res.Headers[header.Key] = string.Join(", ", header.Value);
            }
        }

        if (isHead)
        {
            res.ContentLength64 = 0;
            return;
        }

        res.ContentLength64 = respBytes.Length;
        if (respBytes.Length > 0)
        {
            await res.OutputStream.WriteAsync(respBytes, 0, respBytes.Length);
        }
    }

    private string RewriteLocationToLocalhost(string location)
    {
        if (Uri.TryCreate(location, UriKind.Absolute, out var locUri) &&
            string.Equals(locUri.Host, _upstreamBaseUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            return LocalBaseUrl.TrimEnd('/') + locUri.PathAndQuery + locUri.Fragment;
        }
        return location;
    }

    private string RewriteOriginToUpstream(string value, string upstreamOrigin)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var u) &&
            (u.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
             u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            return upstreamOrigin.TrimEnd('/') + u.PathAndQuery;
        }
        return value;
    }

    public static string RewriteSetCookieForLocalhost(string rawCookie)
    {
        string result = Regex.Replace(rawCookie, @"\s*;\s*Secure(?=\s*;|\s*$)", "", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\s*;\s*Domain=[^;]*", "", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"SameSite\s*=\s*None", "SameSite=Lax", RegexOptions.IgnoreCase);
        return result;
    }

    private static async Task<byte[]> ReadBodyBytesAsync(HttpListenerRequest req)
    {
        if (!req.HasEntityBody) return Array.Empty<byte>();
        using var ms = new MemoryStream();
        await req.InputStream.CopyToAsync(ms);
        return ms.ToArray();
    }

    private static Task WriteTextResponseAsync(
        HttpListenerResponse res,
        int statusCode,
        string contentType,
        string text,
        bool isHead)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return WriteBytesResponseAsync(res, statusCode, contentType, bytes, isHead);
    }

    private static async Task WriteBytesResponseAsync(
        HttpListenerResponse res,
        int statusCode,
        string contentType,
        byte[] bytes,
        bool isHead)
    {
        res.StatusCode = statusCode;
        res.ContentType = contentType;
        if (isHead)
        {
            res.ContentLength64 = 0;
            return;
        }

        res.ContentLength64 = bytes.Length;
        if (bytes.Length > 0)
        {
            await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        try { _http.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
