using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace POS_launcher;

/// <summary>
/// Background health probe targeting OnlineUrl so proxy & sync know immediately
/// whether the remote server is reachable without blocking the UI thread.
/// </summary>
public sealed class ConnectivityMonitor : IDisposable
{
    private readonly Uri _probeUri;
    private readonly int _intervalSeconds;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private volatile bool _isOnline = true;
    private int _started;
    private bool _disposed;

    public bool IsOnline => _isOnline;

    public event Action<bool>? StatusChanged;

    public ConnectivityMonitor(string onlineUrl, int intervalSeconds = 5)
    {
        if (!Uri.TryCreate(onlineUrl, UriKind.Absolute, out var uri))
        {
            uri = new Uri("https://www.example.com/");
        }
        _probeUri = uri;
        _intervalSeconds = Math.Clamp(intervalSeconds, 2, 60);

        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMilliseconds(2500)
        };
    }

    public void Start()
    {
        if (_disposed || Interlocked.Exchange(ref _started, 1) == 1)
            return;

        _ = Task.Run(ProbeLoopAsync);
    }

    private async Task ProbeLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await CheckNowAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_intervalSeconds), _cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async Task<bool> CheckNowAsync(CancellationToken ct = default)
    {
        bool reachable = false;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, _probeUri);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode == HttpStatusCode.MethodNotAllowed)
            {
                using var getReq = new HttpRequestMessage(HttpMethod.Get, _probeUri);
                using var getResp = await _http.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, ct);
                reachable = IsReachableStatus(getResp.StatusCode);
            }
            else
            {
                reachable = IsReachableStatus(resp.StatusCode);
            }
        }
        catch
        {
            reachable = false;
        }

        UpdateState(reachable);
        return reachable;
    }

    public void ReportNetworkFailure() => UpdateState(false);

    public void ReportNetworkSuccess() => UpdateState(true);

    private static bool IsReachableStatus(HttpStatusCode code)
    {
        int n = (int)code;
        return n != 502 && n != 503 && n != 504;
    }

    private void UpdateState(bool online)
    {
        if (_isOnline == online)
            return;

        _isOnline = online;
        try
        {
            StatusChanged?.Invoke(online);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _cts.Dispose(); } catch { }
        try { _http.Dispose(); } catch { }
    }
}
