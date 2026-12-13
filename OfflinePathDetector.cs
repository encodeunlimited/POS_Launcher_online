using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace POS_launcher;

/// <summary>
/// Automatically discovers checkout/order POST endpoints and background polling
/// endpoints across any web POS system via:
/// 1. Manual launcher.json overrides (always respected)
/// 2. App-advertised HTTP headers or HTML &lt;meta&gt; tags
/// 3. Online traffic observation (receipt-producing POSTs + repeating polls)
/// 4. Safe keyword heuristics + strict auth/admin/void denylist
/// </summary>
public sealed class OfflinePathDetector
{
    private static readonly HashSet<string> DeniedSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "login", "logout", "auth", "register", "password", "token", "verify",
        "delete", "remove", "void", "cancel", "refund",
        "admin", "settings", "users", "report", "reports",
        "export", "import", "backup", "search", "filter",
        "ping", "poll", "heartbeat", "keepalive", "sync",
        "printers", "notifications", "read"
    };

    private static readonly string[] SaleKeywords =
    {
        "checkout", "sale", "sales", "order", "orders",
        "invoice", "invoices", "bill", "bills",
        "payment", "payments", "pay", "kot",
        "pos/send", "transaction", "transactions",
        "receipt", "cart/complete", "complete-order", "place-order"
    };

    private static readonly string[] PollKeywords =
    {
        "/ping", "/poll", "/heartbeat", "/keepalive",
        "/notifications/count", "/notifications/poll", "/printers/sync"
    };

    private static readonly string[] HtmlReceiptSignals =
    {
        "print-jobs", "printable-receipt", "ticket-slip",
        "safeThermalPrintHtml", "triggerDirectPrint", "window.print(", "clear-cart"
    };

    private static readonly string[] JsonSaleKeys =
    {
        "\"order_id\"", "\"invoice_id\"", "\"invoice_no\"", "\"sale_id\"",
        "\"receipt_no\"", "\"receipt_id\"", "\"transaction_id\"",
        "\"bill_id\"", "\"order_number\""
    };

    private readonly string _host;
    private readonly LauncherConfig _config;
    private readonly OfflineStore _store;
    private readonly object _lock = new();

    private readonly HashSet<string> _learnedQueuePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _learnedPollPaths = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _metaQueuePaths = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _metaPollPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Queue<DateTime>> _recentHits = new(StringComparer.OrdinalIgnoreCase);

    public OfflinePathDetector(string host, LauncherConfig config, OfflineStore store)
    {
        _host = (host ?? "default").Trim().ToLowerInvariant();
        _config = config;
        _store = store;

        foreach (var p in _store.GetLearnedPaths(_host, "queue"))
            _learnedQueuePaths.Add(NormalizePath(p));
        foreach (var p in _store.GetLearnedPaths(_host, "poll"))
            _learnedPollPaths.Add(NormalizePath(p));
        foreach (var p in _store.GetLearnedPaths(_host, "meta_queue"))
            _metaQueuePaths.Add(NormalizePath(p));
        foreach (var p in _store.GetLearnedPaths(_host, "meta_poll"))
            _metaPollPaths.Add(NormalizePath(p));
    }

    public bool ShouldQueueWrite(string pathOnly)
    {
        string norm = NormalizePath(pathOnly);

        if (MatchesAnyPath(norm, _config.OfflineQueuePaths))
            return true;

        if (!_config.IsAutoPathDetection)
            return false;

        lock (_lock)
        {
            if (MatchesAnyPath(norm, _metaQueuePaths))
                return true;
        }

        if (IsDeniedForQueue(norm))
            return false;

        lock (_lock)
        {
            if (MatchesAnyPath(norm, _learnedQueuePaths))
                return true;
        }

        return MatchesSaleKeywords(norm);
    }

    public bool ShouldIgnorePoll(string method, string pathOnly)
    {
        string norm = NormalizePath(pathOnly);

        if (MatchesAnyPath(norm, _config.OfflineIgnorePollPaths))
            return true;

        if (!_config.IsAutoPathDetection)
            return false;

        lock (_lock)
        {
            if (MatchesAnyPath(norm, _metaPollPaths))
                return true;
            if (MatchesAnyPath(norm, _learnedPollPaths))
                return true;
        }

        return MatchesPollKeywords(norm);
    }

    public void ObserveOnlineResponse(
        string method,
        string pathOnly,
        int statusCode,
        string? contentType,
        byte[] body,
        HttpResponseMessage upResp)
    {
        if (statusCode < 200 || statusCode >= 300)
            return;

        string norm = NormalizePath(pathOnly);
        string ct = contentType ?? "";

        // 1. HTTP header discovery
        if (upResp.Headers.TryGetValues("X-POS-Offline-Queue", out var hQueueVals))
        {
            var parsed = ParseCsvPaths(string.Join(",", hQueueVals));
            if (parsed.Count > 0) UpdateMetaSet("meta_queue", parsed, "header");
        }
        if (upResp.Headers.TryGetValues("X-POS-Offline-Ignore", out var hIgnoreVals))
        {
            var parsed = ParseCsvPaths(string.Join(",", hIgnoreVals));
            if (parsed.Count > 0) UpdateMetaSet("meta_poll", parsed, "header");
        }

        // 2. HTML <meta> discovery
        string? textSample = null;
        if (ct.Contains("text/html", StringComparison.OrdinalIgnoreCase) && body.Length > 0 && body.Length <= 512_000)
        {
            textSample = DecodeSample(body, 65536);
            var metaQueue = ExtractMetaContent(textSample, "pos-offline-queue");
            if (metaQueue != null)
            {
                var parsed = ParseCsvPaths(metaQueue);
                if (parsed.Count > 0) UpdateMetaSet("meta_queue", parsed, "meta");
            }
            var metaIgnore = ExtractMetaContent(textSample, "pos-offline-ignore");
            if (metaIgnore != null)
            {
                var parsed = ParseCsvPaths(metaIgnore);
                if (parsed.Count > 0) UpdateMetaSet("meta_poll", parsed, "meta");
            }
        }

        // 3. Auto-learn receipt / sale POST endpoints
        if (method.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
            !IsDeniedForQueue(norm) &&
            body.Length > 0)
        {
            textSample ??= DecodeSample(body, 65536);
            string? learnedSource = null;

            if (ct.Contains("text/html", StringComparison.OrdinalIgnoreCase) || textSample.Contains('<'))
            {
                foreach (var sig in HtmlReceiptSignals)
                {
                    if (textSample.Contains(sig, StringComparison.OrdinalIgnoreCase))
                    {
                        learnedSource = "receipt_html";
                        break;
                    }
                }
            }

            if (learnedSource == null &&
                (ct.Contains("application/json", StringComparison.OrdinalIgnoreCase) || textSample.TrimStart().StartsWith("{")))
            {
                foreach (var key in JsonSaleKeys)
                {
                    if (textSample.Contains(key, StringComparison.OrdinalIgnoreCase))
                    {
                        learnedSource = "receipt_json";
                        break;
                    }
                }
            }

            if (learnedSource != null)
            {
                bool isNew;
                lock (_lock)
                {
                    isNew = _learnedQueuePaths.Add(norm);
                }
                if (isNew)
                {
                    try { _store.RecordLearnedPath(_host, "queue", norm, learnedSource); } catch { }
                }
                return;
            }
        }

        // 4. Auto-learn background polling endpoints (3+ hits in 60s)
        if (!IsAuthOrAdminPath(norm) &&
            !MatchesAnyPath(norm, _config.OfflineQueuePaths) &&
            !(method.Equals("POST", StringComparison.OrdinalIgnoreCase) && MatchesSaleKeywords(norm)))
        {
            bool alreadyKnown;
            lock (_lock)
            {
                alreadyKnown = _metaQueuePaths.Contains(norm) ||
                               _learnedQueuePaths.Contains(norm) ||
                               _learnedPollPaths.Contains(norm);
            }
            if (alreadyKnown) return;

            bool promoted = false;
            string hitKey = method.ToUpperInvariant() + " " + norm;
            DateTime now = DateTime.UtcNow;

            lock (_lock)
            {
                if (!_recentHits.TryGetValue(hitKey, out var queue))
                {
                    queue = new Queue<DateTime>();
                    _recentHits[hitKey] = queue;
                }

                queue.Enqueue(now);
                while (queue.Count > 0 && (now - queue.Peek()).TotalSeconds > 60)
                {
                    queue.Dequeue();
                }

                if (queue.Count >= 3 && _learnedPollPaths.Add(norm))
                {
                    promoted = true;
                }
            }

            if (promoted)
            {
                try { _store.RecordLearnedPath(_host, "poll", norm, "poll_freq"); } catch { }
            }
        }
    }

    public List<LearnedPathEntry> GetLearnedSummary() => _store.GetAllLearnedPaths(_host);

    public void ClearLearned()
    {
        lock (_lock)
        {
            _learnedQueuePaths.Clear();
            _learnedPollPaths.Clear();
            _metaQueuePaths.Clear();
            _metaPollPaths.Clear();
            _recentHits.Clear();
        }
        _store.ClearLearnedPaths(_host);
    }

    private void UpdateMetaSet(string kind, List<string> paths, string source)
    {
        var newSet = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        bool changed;
        lock (_lock)
        {
            var existing = kind == "meta_queue" ? _metaQueuePaths : _metaPollPaths;
            changed = !existing.SetEquals(newSet);
            if (changed)
            {
                if (kind == "meta_queue") _metaQueuePaths = newSet;
                else _metaPollPaths = newSet;
            }
        }

        if (changed)
        {
            try { _store.ReplaceMetaPaths(_host, kind, newSet, source); } catch { }
        }
    }

    public static bool IsDeniedForQueue(string normPath)
    {
        string[] segments = normPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (DeniedSegments.Contains(seg))
                return true;
        }
        return false;
    }

    private static bool IsAuthOrAdminPath(string normPath)
    {
        string[] segments = normPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg.Equals("login", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("logout", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("auth", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("admin", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("settings", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("void", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("delete", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesSaleKeywords(string normPath)
    {
        string[] segments = normPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var kw in SaleKeywords)
        {
            if (kw.Contains('/'))
            {
                if (normPath.Contains("/" + kw, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else
            {
                foreach (var seg in segments)
                {
                    if (seg.Equals(kw, StringComparison.OrdinalIgnoreCase) ||
                        seg.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool MatchesPollKeywords(string normPath)
    {
        foreach (var kw in PollKeywords)
        {
            if (normPath.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool MatchesAnyPath(string normPath, IEnumerable<string>? patterns)
    {
        if (patterns == null) return false;
        foreach (var raw in patterns)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string p = NormalizePath(raw);
            if (normPath.Equals(p, StringComparison.OrdinalIgnoreCase))
                return true;
            if (p != "/" && normPath.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        string p = path.Trim();
        int q = p.IndexOf('?');
        if (q >= 0) p = p[..q];
        if (!p.StartsWith("/")) p = "/" + p;
        if (p.Length > 1) p = p.TrimEnd('/');
        return p;
    }

    private static List<string> ParseCsvPaths(string csv)
    {
        return csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                  .Select(NormalizePath)
                  .Where(s => s.Length > 1)
                  .Distinct(StringComparer.OrdinalIgnoreCase)
                  .ToList();
    }

    private static string DecodeSample(byte[] body, int maxBytes)
    {
        int len = Math.Min(body.Length, maxBytes);
        return Encoding.UTF8.GetString(body, 0, len);
    }

    private static string? ExtractMetaContent(string html, string metaName)
    {
        var m1 = Regex.Match(html,
            $@"<meta\s+[^>]*name\s*=\s*[""']{Regex.Escape(metaName)}[""'][^>]*content\s*=\s*[""']([^""']+)[""']",
            RegexOptions.IgnoreCase);
        if (m1.Success) return m1.Groups[1].Value;

        var m2 = Regex.Match(html,
            $@"<meta\s+[^>]*content\s*=\s*[""']([^""']+)[""'][^>]*name\s*=\s*[""']{Regex.Escape(metaName)}[""']",
            RegexOptions.IgnoreCase);
        if (m2.Success) return m2.Groups[1].Value;

        return null;
    }
}
