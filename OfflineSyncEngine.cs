using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace POS_launcher;

public sealed class SyncStatusSnapshot
{
    public bool IsOnline { get; init; }
    public bool IsSyncing { get; init; }
    public int PendingCount { get; init; }
    public int FailedCount { get; init; }
    public int SyncedCount { get; init; }
    public bool LoginRequired { get; init; }
    public string Message { get; init; } = "";
}

/// <summary>
/// Replays queued offline transactions in strict FIFO order whenever the
/// upstream server becomes reachable, refreshing session CSRF tokens first.
/// </summary>
public sealed class OfflineSyncEngine : IDisposable
{
    private readonly LauncherConfig _config;
    private readonly OfflineStore _store;
    private readonly ConnectivityMonitor _monitor;
    private readonly Func<string?> _getCookieHeader;
    private readonly Uri _upstreamBaseUri;
    private readonly string _entryPathAndQuery;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private volatile bool _isSyncing;
    private volatile bool _loginRequired;
    private string _lastMessage = "";
    private int _started;
    private bool _disposed;

    public event Action<SyncStatusSnapshot>? StatusChanged;

    public OfflineSyncEngine(
        LauncherConfig config,
        OfflineStore store,
        ConnectivityMonitor monitor,
        Func<string?> getCookieHeader)
    {
        _config = config;
        _store = store;
        _monitor = monitor;
        _getCookieHeader = getCookieHeader;

        string rawOnline = string.IsNullOrWhiteSpace(config.OnlineUrl)
            ? (config.StartUrl ?? "https://www.example.com/")
            : config.OnlineUrl;

        if (!Uri.TryCreate(rawOnline, UriKind.Absolute, out var uri))
        {
            uri = new Uri("https://www.example.com/");
        }
        _upstreamBaseUri = new Uri(uri.GetLeftPart(UriPartial.Authority));
        _entryPathAndQuery = string.IsNullOrWhiteSpace(uri.PathAndQuery) ? "/" : uri.PathAndQuery;

        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        _monitor.StatusChanged += OnConnectivityChanged;
    }

    public void Start()
    {
        if (_disposed || Interlocked.Exchange(ref _started, 1) == 1)
            return;

        PublishSnapshot();
        _ = Task.Run(PeriodicLoopAsync);
    }

    public SyncStatusSnapshot GetSnapshot()
    {
        var (pending, failed, synced) = _store.GetCounts();
        return new SyncStatusSnapshot
        {
            IsOnline = _monitor.IsOnline,
            IsSyncing = _isSyncing,
            PendingCount = pending,
            FailedCount = failed,
            SyncedCount = synced,
            LoginRequired = _loginRequired,
            Message = _lastMessage
        };
    }

    public void NotifyQueueChanged() => PublishSnapshot();

    public void TriggerSync()
    {
        if (_disposed || _isSyncing) return;
        _ = Task.Run(() => SyncNowAsync(_cts.Token));
    }

    private void OnConnectivityChanged(bool online)
    {
        PublishSnapshot();
        if (online)
        {
            TriggerSync();
        }
    }

    private async Task PeriodicLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), _cts.Token);
                if (_monitor.IsOnline && !_isSyncing)
                {
                    var (pending, _, _) = _store.GetCounts();
                    if (pending > 0)
                    {
                        await SyncNowAsync(_cts.Token);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }
        }
    }

    public async Task SyncNowAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        await _syncLock.WaitAsync(ct);

        try
        {
            var pendingList = _store.GetPendingTransactions();
            if (pendingList.Count == 0)
            {
                _loginRequired = false;
                _lastMessage = "";
                PublishSnapshot();
                return;
            }

            if (!_monitor.IsOnline)
            {
                _lastMessage = $"Offline • {pendingList.Count} pending";
                PublishSnapshot();
                return;
            }

            _isSyncing = true;
            _loginRequired = false;
            _lastMessage = $"Syncing 0/{pendingList.Count}...";
            PublishSnapshot();

            string? cookieHeader = _getCookieHeader();
            if (string.IsNullOrWhiteSpace(cookieHeader))
            {
                cookieHeader = _store.GetMeta("latest_cookie");
            }

            var (csrfToken, loginRequired, probeFailed) = await FetchFreshCsrfAsync(cookieHeader, ct);
            if (probeFailed)
            {
                _monitor.ReportNetworkFailure();
                _lastMessage = "Connection interrupted during sync";
                return;
            }

            if (loginRequired)
            {
                _loginRequired = true;
                _lastMessage = $"Re-login required to sync {pendingList.Count} offline order(s)";
                return;
            }

            int done = 0;
            foreach (var tx in pendingList)
            {
                ct.ThrowIfCancellationRequested();

                _lastMessage = $"Syncing {done + 1}/{pendingList.Count}...";
                PublishSnapshot();

                var outcome = await ReplayOneAsync(tx, cookieHeader, csrfToken, ct);
                if (outcome == ReplayOutcome.Success)
                {
                    _store.MarkSynced(tx.Id);
                    done++;
                }
                else if (outcome == ReplayOutcome.CsrfRetryNeeded)
                {
                    var (refreshedToken, needLogin, netFail) = await FetchFreshCsrfAsync(cookieHeader, ct);
                    if (netFail)
                    {
                        _monitor.ReportNetworkFailure();
                        break;
                    }
                    if (needLogin)
                    {
                        _loginRequired = true;
                        _lastMessage = $"Re-login required to sync {pendingList.Count - done} offline order(s)";
                        break;
                    }
                    csrfToken = refreshedToken;
                    var retryOutcome = await ReplayOneAsync(tx, cookieHeader, csrfToken, ct);
                    if (retryOutcome == ReplayOutcome.Success)
                    {
                        _store.MarkSynced(tx.Id);
                        done++;
                    }
                    else if (retryOutcome == ReplayOutcome.LoginRequired)
                    {
                        _loginRequired = true;
                        _lastMessage = $"Re-login required to sync {pendingList.Count - done} offline order(s)";
                        break;
                    }
                    else if (retryOutcome == ReplayOutcome.NetworkFailure)
                    {
                        _monitor.ReportNetworkFailure();
                        break;
                    }
                    else
                    {
                        _store.MarkError(tx.Id, "Rejected with 403 Forbidden after CSRF refresh", tx.RetryCount + 1 >= 3);
                    }
                }
                else if (outcome == ReplayOutcome.LoginRequired)
                {
                    _loginRequired = true;
                    _lastMessage = $"Re-login required to sync {pendingList.Count - done} offline order(s)";
                    break;
                }
                else if (outcome == ReplayOutcome.NetworkFailure)
                {
                    _monitor.ReportNetworkFailure();
                    _lastMessage = "Network dropped during sync";
                    break;
                }
                // ClientError already recorded inside ReplayOneAsync
            }

            if (!_loginRequired)
            {
                var (remPending, remFailed, _) = _store.GetCounts();
                _lastMessage = remPending == 0 && remFailed == 0
                    ? (done > 0 ? $"Synced {done} offline order(s)" : "")
                    : $"{remPending} pending, {remFailed} failed";
            }
        }
        finally
        {
            _isSyncing = false;
            PublishSnapshot();
            _syncLock.Release();
        }
    }

    private enum ReplayOutcome
    {
        Success,
        NetworkFailure,
        LoginRequired,
        CsrfRetryNeeded,
        ClientError
    }

    private async Task<ReplayOutcome> ReplayOneAsync(
        QueuedTransaction tx,
        string? cookieHeader,
        string? freshCsrfToken,
        CancellationToken ct)
    {
        try
        {
            var targetUri = new Uri(_upstreamBaseUri, tx.PathAndQuery);
            using var req = new HttpRequestMessage(new HttpMethod(tx.Method), targetUri);

            string origin = _upstreamBaseUri.GetLeftPart(UriPartial.Authority);
            req.Headers.TryAddWithoutValidation("Origin", origin);
            req.Headers.TryAddWithoutValidation("Referer", origin + "/");
            req.Headers.TryAddWithoutValidation("X-Offline-Tx-Id", tx.ClientTxId);

            if (!string.IsNullOrWhiteSpace(cookieHeader))
                req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            if (!string.IsNullOrWhiteSpace(tx.AcceptHeader))
                req.Headers.TryAddWithoutValidation("Accept", tx.AcceptHeader);
            if (tx.IsHtmx)
                req.Headers.TryAddWithoutValidation("HX-Request", "true");
            if (!string.IsNullOrWhiteSpace(freshCsrfToken))
                req.Headers.TryAddWithoutValidation("X-CSRF-Token", freshCsrfToken);

            byte[] payload = PreparePayloadWithCsrf(tx.ContentType, tx.Body, freshCsrfToken);
            var content = new ByteArrayContent(payload);
            content.Headers.TryAddWithoutValidation("Content-Type", tx.ContentType);
            req.Content = content;

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            int code = (int)resp.StatusCode;

            if (code >= 200 && code < 300)
                return ReplayOutcome.Success;

            if (code == 401)
                return ReplayOutcome.LoginRequired;

            if (code >= 300 && code < 400)
            {
                string loc = resp.Headers.Location?.ToString() ?? "";
                if (loc.Contains("/login", StringComparison.OrdinalIgnoreCase))
                    return ReplayOutcome.LoginRequired;

                // Non-login redirect after POST (PRG pattern) means server accepted it
                return ReplayOutcome.Success;
            }

            if (code == 403)
                return ReplayOutcome.CsrfRetryNeeded;

            if (code >= 500)
                return ReplayOutcome.NetworkFailure;

            string bodyPreview = await resp.Content.ReadAsStringAsync(ct);
            if (bodyPreview.Length > 200) bodyPreview = bodyPreview[..200];
            _store.MarkError(tx.Id, $"HTTP {code}: {bodyPreview}", tx.RetryCount + 1 >= 3);
            return ReplayOutcome.ClientError;
        }
        catch
        {
            return ReplayOutcome.NetworkFailure;
        }
    }

    private async Task<(string? CsrfToken, bool LoginRequired, bool ProbeFailed)> FetchFreshCsrfAsync(
        string? cookieHeader,
        CancellationToken ct)
    {
        var candidatePaths = new List<string> { _entryPathAndQuery };
        if (!candidatePaths.Contains("/pos", StringComparer.OrdinalIgnoreCase))
            candidatePaths.Add("/pos");
        if (!candidatePaths.Contains("/", StringComparer.OrdinalIgnoreCase))
            candidatePaths.Add("/");

        foreach (var path in candidatePaths)
        {
            try
            {
                var uri = new Uri(_upstreamBaseUri, path);
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                if (!string.IsNullOrWhiteSpace(cookieHeader))
                    req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);

                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
                int code = (int)resp.StatusCode;

                if (code >= 502 && code <= 504)
                    return (null, false, true);

                if (code == 401)
                    return (null, true, false);

                if (code >= 300 && code < 400)
                {
                    string loc = resp.Headers.Location?.ToString() ?? "";
                    if (loc.Contains("/login", StringComparison.OrdinalIgnoreCase))
                        return (null, true, false);
                    continue;
                }

                if (code == 200)
                {
                    string html = await resp.Content.ReadAsStringAsync(ct);
                    string? token = ExtractCsrfTokenFromHtml(html);
                    if (!string.IsNullOrWhiteSpace(token))
                        return (token, false, false);
                }
            }
            catch
            {
                return (null, false, true);
            }
        }

        return (null, false, false);
    }

    public static string? ExtractCsrfTokenFromHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        var m1 = Regex.Match(html,
            @"<meta\s+[^>]*name\s*=\s*[""']csrf-token[""'][^>]*content\s*=\s*[""']([^""']+)[""']",
            RegexOptions.IgnoreCase);
        if (m1.Success) return m1.Groups[1].Value;

        var m2 = Regex.Match(html,
            @"<meta\s+[^>]*content\s*=\s*[""']([^""']+)[""'][^>]*name\s*=\s*[""']csrf-token[""']",
            RegexOptions.IgnoreCase);
        if (m2.Success) return m2.Groups[1].Value;

        var m3 = Regex.Match(html,
            @"name\s*=\s*[""'](?:_csrf_token|_token)[""'][^>]*value\s*=\s*[""']([^""']+)[""']",
            RegexOptions.IgnoreCase);
        if (m3.Success) return m3.Groups[1].Value;

        var m4 = Regex.Match(html,
            @"window\.CSRF_TOKEN\s*=\s*[""']([^""']+)[""']",
            RegexOptions.IgnoreCase);
        if (m4.Success) return m4.Groups[1].Value;

        return null;
    }

    public static byte[] PreparePayloadWithCsrf(string contentType, byte[] body, string? freshCsrfToken)
    {
        if (string.IsNullOrWhiteSpace(freshCsrfToken) || body.Length == 0)
            return body;

        if (!contentType.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            return body;

        string raw = Encoding.UTF8.GetString(body);
        var parts = raw.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var updated = new List<string>(parts.Length + 1);
        bool replaced = false;

        foreach (var part in parts)
        {
            int idx = part.IndexOf('=');
            if (idx > 0)
            {
                string k = Uri.UnescapeDataString(part[..idx].Replace('+', ' '));
                if (k.Equals("_csrf_token", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("_token", StringComparison.OrdinalIgnoreCase))
                {
                    updated.Add($"{part[..idx]}={Uri.EscapeDataString(freshCsrfToken)}");
                    replaced = true;
                    continue;
                }
            }
            updated.Add(part);
        }

        if (!replaced)
        {
            updated.Add($"_csrf_token={Uri.EscapeDataString(freshCsrfToken)}");
        }

        return Encoding.UTF8.GetBytes(string.Join("&", updated));
    }

    private void PublishSnapshot()
    {
        try
        {
            StatusChanged?.Invoke(GetSnapshot());
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _monitor.StatusChanged -= OnConnectivityChanged;
        try { _cts.Cancel(); } catch { }
        try { _cts.Dispose(); } catch { }
        try { _http.Dispose(); } catch { }
        try { _syncLock.Dispose(); } catch { }
    }
}
