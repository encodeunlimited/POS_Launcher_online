using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace POS_launcher;

/// <summary>
/// Builds human-readable transaction summaries and immediate synthetic receipts
/// when a checkout/order POST is queued offline.
/// </summary>
public static class OfflineReceiptRenderer
{
    private sealed class ParsedOrder
    {
        public string PaymentMethod { get; set; } = "";
        public string Channel { get; set; } = "";
        public string TableId { get; set; } = "";
        public decimal Discount { get; set; }
        public decimal? TotalOverride { get; set; }
        public List<ParsedItem> Items { get; } = new();
    }

    private sealed class ParsedItem
    {
        public string Name { get; set; } = "Item";
        public decimal Quantity { get; set; } = 1;
        public decimal UnitPrice { get; set; }
    }

    public static string BuildSummary(string pathAndQuery, string contentType, byte[] body)
    {
        var parsed = TryParsePayload(contentType, body);
        if (parsed.Items.Count > 0)
        {
            decimal total = ComputeTotal(parsed);
            string method = string.IsNullOrWhiteSpace(parsed.PaymentMethod) ? "sale" : parsed.PaymentMethod;
            return $"{pathAndQuery} • {method} • {parsed.Items.Count} item(s) • {total:0.00}";
        }

        if (parsed.TotalOverride.HasValue)
        {
            string method = string.IsNullOrWhiteSpace(parsed.PaymentMethod) ? "sale" : parsed.PaymentMethod;
            return $"{pathAndQuery} • {method} • {parsed.TotalOverride.Value:0.00}";
        }

        return $"POST {pathAndQuery} ({body.Length} bytes)";
    }

    public static string BuildOfflineResponse(QueuedTransaction tx, bool autoPrint, out string responseContentType)
    {
        string accept = tx.AcceptHeader ?? "";
        bool wantsJson = !tx.IsHtmx &&
                         (accept.Contains("application/json", StringComparison.OrdinalIgnoreCase) ||
                          (tx.ContentType.Contains("application/json", StringComparison.OrdinalIgnoreCase) &&
                           tx.PathAndQuery.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)));

        if (wantsJson)
        {
            responseContentType = "application/json; charset=utf-8";
            return JsonSerializer.Serialize(new
            {
                success = true,
                offline_queued = true,
                client_tx_id = tx.ClientTxId,
                queue_id = tx.Id,
                message = "Saved offline. Will sync automatically when online."
            });
        }

        responseContentType = "text/html; charset=utf-8";
        var parsed = TryParsePayload(tx.ContentType, tx.Body);
        string shortRef = "OFF-" + (tx.ClientTxId.Length >= 6 ? tx.ClientTxId[..6].ToUpperInvariant() : tx.ClientTxId.ToUpperInvariant());
        string localTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        decimal total = ComputeTotal(parsed);

        var rowsHtml = new StringBuilder();
        if (parsed.Items.Count > 0)
        {
            foreach (var item in parsed.Items)
            {
                decimal lineTotal = item.Quantity * item.UnitPrice;
                rowsHtml.Append($@"
<tr>
  <td style=""padding:3px 0;text-align:left;"">{WebUtility.HtmlEncode(item.Name)} x{item.Quantity:0.##}</td>
  <td style=""padding:3px 0;text-align:right;white-space:nowrap;"">{lineTotal:0.00}</td>
</tr>");
            }
        }
        else
        {
            rowsHtml.Append($@"
<tr>
  <td style=""padding:3px 0;text-align:left;"">Offline Transaction ({WebUtility.HtmlEncode(tx.PathAndQuery)})</td>
  <td style=""padding:3px 0;text-align:right;"">{total:0.00}</td>
</tr>");
        }

        string discountRow = parsed.Discount > 0
            ? $@"<tr><td style=""padding:2px 0;"">Discount</td><td style=""padding:2px 0;text-align:right;"">-{parsed.Discount:0.00}</td></tr>"
            : "";

        string channelLine = string.IsNullOrWhiteSpace(parsed.Channel)
            ? ""
            : $"<div>Channel: <strong>{WebUtility.HtmlEncode(parsed.Channel)}</strong>" +
              (string.IsNullOrWhiteSpace(parsed.TableId) ? "" : $" | Table: <strong>{WebUtility.HtmlEncode(parsed.TableId)}</strong>") +
              "</div>";

        string paymentLine = string.IsNullOrWhiteSpace(parsed.PaymentMethod)
            ? ""
            : $"<div>Payment: <strong>{WebUtility.HtmlEncode(parsed.PaymentMethod.ToUpperInvariant())}</strong></div>";

        string slipHtml = $@"
<div class=""ticket-slip"" id=""offline-slip-{shortRef}"" style=""font-family:monospace;font-size:12px;color:#000;background:#fff;padding:8px 4px;max-width:270px;margin:0 auto;"">
  <div style=""text-align:center;border-bottom:1px dashed #000;padding-bottom:6px;margin-bottom:6px;"">
    <div style=""font-size:15px;font-weight:bold;"">OFFLINE RECEIPT</div>
    <div style=""font-size:11px;"">(PENDING CLOUD SYNC)</div>
    <div style=""font-size:11px;margin-top:3px;"">Ref: {shortRef}</div>
    <div style=""font-size:11px;"">{localTime}</div>
  </div>
  <div style=""font-size:11px;margin-bottom:6px;"">
    {channelLine}
    {paymentLine}
  </div>
  <table style=""width:100%;border-collapse:collapse;font-size:12px;border-top:1px dashed #000;border-bottom:1px dashed #000;"">
    <tbody>
      {rowsHtml}
      {discountRow}
    </tbody>
  </table>
  <div style=""display:flex;justify-content:space-between;font-weight:bold;font-size:14px;padding-top:6px;"">
    <span>TOTAL</span>
    <span>{total:0.00}</span>
  </div>
  <div style=""text-align:center;font-size:10px;margin-top:8px;border-top:1px dashed #000;padding-top:5px;"">
    Saved locally. Auto-syncs when internet returns.
  </div>
</div>";

        string slipHtmlJson = JsonSerializer.Serialize(slipHtml);
        string txIdJson = JsonSerializer.Serialize(tx.ClientTxId);
        string autoPrintFlag = autoPrint ? "true" : "false";

        return $@"
<div id=""offline-receipt-overlay"" style=""position:fixed;inset:0;z-index:99990;background:rgba(15,23,42,0.72);display:flex;align-items:center;justify-content:center;padding:16px;font-family:system-ui,-apple-system,Segoe UI,sans-serif;"">
  <div style=""background:#fff;color:#1e293b;border-radius:16px;max-width:400px;width:100%;box-shadow:0 20px 50px rgba(0,0,0,0.35);overflow:hidden;border:2px solid #f59e0b;"">
    <div style=""background:#fef3c7;color:#92400e;padding:12px 16px;display:flex;align-items:center;justify-content:space-between;border-bottom:1px solid #fde68a;"">
      <div>
        <div style=""font-weight:800;font-size:14px;"">Saved Offline • Pending Sync</div>
        <div style=""font-size:12px;opacity:0.9;"">Ref #{shortRef} — will auto-sync on reconnect</div>
      </div>
      <button type=""button"" onclick=""var el=document.getElementById('offline-receipt-overlay'); if(el) el.remove();"" style=""background:#fff;border:1px solid #f59e0b;color:#92400e;border-radius:8px;padding:4px 10px;font-weight:700;cursor:pointer;"">✕</button>
    </div>
    <div id=""printable-receipt"" style=""padding:14px 16px;max-height:60vh;overflow-y:auto;background:#fff;"">
      {slipHtml}
    </div>
    <div style=""padding:12px 16px;background:#f8fafc;border-top:1px solid #e2e8f0;display:flex;gap:8px;"">
      <button type=""button"" onclick=""window.__printOfflineReceipt && window.__printOfflineReceipt()"" style=""flex:1;background:#0f172a;color:#fff;border:none;border-radius:10px;padding:10px 14px;font-weight:700;font-size:13px;cursor:pointer;"">Print Receipt</button>
      <button type=""button"" onclick=""var el=document.getElementById('offline-receipt-overlay'); if(el) el.remove();"" style=""background:#e2e8f0;color:#1e293b;border:none;border-radius:10px;padding:10px 16px;font-weight:700;font-size:13px;cursor:pointer;"">Done</button>
    </div>
  </div>
</div>
<script>
(function() {{
    var slipHtml = {slipHtmlJson};
    window.__printOfflineReceipt = function() {{
        try {{
            if (window.chrome && window.chrome.webview) {{
                window.chrome.webview.postMessage(JSON.stringify({{
                    action: 'print-jobs',
                    jobs: [{{ printer: '', html: slipHtml }}]
                }}));
                return true;
            }}
        }} catch(e) {{}}
        if (typeof window.safeThermalPrintHtml === 'function') {{
            window.safeThermalPrintHtml(slipHtml, '');
            return true;
        }}
        window.print();
        return false;
    }};

    try {{ window.dispatchEvent(new CustomEvent('clear-cart')); }} catch(e) {{}}
    try {{ window.dispatchEvent(new CustomEvent('pos-offline-queued', {{ detail: {{ txId: {txIdJson} }} }})); }} catch(e) {{}}

    if ({autoPrintFlag}) {{
        setTimeout(function() {{
            if (window.chrome && window.chrome.webview) {{
                window.__printOfflineReceipt();
            }}
        }}, 120);
    }}
}})();
</script>";
    }

    private static decimal ComputeTotal(ParsedOrder parsed)
    {
        if (parsed.Items.Count > 0)
        {
            decimal sum = 0;
            foreach (var item in parsed.Items)
            {
                sum += item.Quantity * item.UnitPrice;
            }
            return Math.Max(0, sum - parsed.Discount);
        }
        return parsed.TotalOverride ?? 0m;
    }

    private static ParsedOrder TryParsePayload(string contentType, byte[] body)
    {
        var order = new ParsedOrder();
        if (body.Length == 0) return order;

        string text = Encoding.UTF8.GetString(body);
        if (contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase) || text.TrimStart().StartsWith("{"))
        {
            TryParseJsonObject(text, order);
            return order;
        }

        // Default: application/x-www-form-urlencoded
        var form = ParseFormUrlEncoded(text);
        if (form.TryGetValue("payment_method", out var pm)) order.PaymentMethod = pm;
        if (form.TryGetValue("channel", out var ch)) order.Channel = ch;
        if (form.TryGetValue("table_id", out var tid)) order.TableId = tid;
        if (form.TryGetValue("discount", out var disc) && TryDec(disc, out var d)) order.Discount = d;

        if (form.TryGetValue("cash_amount", out var cash) && TryDec(cash, out var cashAmt) && cashAmt > 0)
            order.TotalOverride = (order.TotalOverride ?? 0m) + cashAmt;
        if (form.TryGetValue("card_amount", out var card) && TryDec(card, out var cardAmt) && cardAmt > 0)
            order.TotalOverride = (order.TotalOverride ?? 0m) + cardAmt;
        if (order.TotalOverride == null && form.TryGetValue("total", out var tot) && TryDec(tot, out var totAmt))
            order.TotalOverride = totAmt;

        if (form.TryGetValue("items", out var itemsJson) && !string.IsNullOrWhiteSpace(itemsJson))
        {
            TryParseItemsArray(itemsJson, order);
        }

        return order;
    }

    private static void TryParseJsonObject(string json, ParsedOrder order)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            if (root.TryGetProperty("payment_method", out var pm)) order.PaymentMethod = pm.GetString() ?? "";
            if (root.TryGetProperty("channel", out var ch)) order.Channel = ch.GetString() ?? "";
            if (root.TryGetProperty("table_id", out var tid)) order.TableId = tid.ToString();
            if (root.TryGetProperty("discount", out var disc) && TryReadDec(disc, out var d)) order.Discount = d;
            if (root.TryGetProperty("total", out var tot) && TryReadDec(tot, out var t)) order.TotalOverride = t;

            if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                ReadItemsFromJsonArray(itemsEl, order);
            }
        }
        catch { }
    }

    private static void TryParseItemsArray(string json, ParsedOrder order)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                ReadItemsFromJsonArray(doc.RootElement, order);
            }
        }
        catch { }
    }

    private static void ReadItemsFromJsonArray(JsonElement arr, ParsedOrder order)
    {
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            string name = "Item";
            if (el.TryGetProperty("name", out var nEl) && !string.IsNullOrWhiteSpace(nEl.GetString()))
                name = nEl.GetString()!;
            else if (el.TryGetProperty("product_id", out var idEl))
                name = $"Item #{idEl}";

            decimal qty = 1;
            if (el.TryGetProperty("quantity", out var qEl) && TryReadDec(qEl, out var q)) qty = q;
            else if (el.TryGetProperty("qty", out var q2El) && TryReadDec(q2El, out var q2)) qty = q2;

            decimal price = 0;
            if (el.TryGetProperty("unit_price_qar", out var pEl) && TryReadDec(pEl, out var p)) price = p;
            else if (el.TryGetProperty("price", out var p2El) && TryReadDec(p2El, out var p2)) price = p2;
            else if (el.TryGetProperty("unit_price", out var p3El) && TryReadDec(p3El, out var p3)) price = p3;

            order.Items.Add(new ParsedItem { Name = name, Quantity = qty, UnitPrice = price });
        }
    }

    private static Dictionary<string, string> ParseFormUrlEncoded(string text)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int idx = part.IndexOf('=');
            if (idx <= 0) continue;
            string k = Uri.UnescapeDataString(part[..idx].Replace('+', ' '));
            string v = Uri.UnescapeDataString(part[(idx + 1)..].Replace('+', ' '));
            dict[k] = v;
        }
        return dict;
    }

    private static bool TryDec(string s, out decimal val) =>
        decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out val);

    private static bool TryReadDec(JsonElement el, out decimal val)
    {
        val = 0;
        if (el.ValueKind == JsonValueKind.Number) return el.TryGetDecimal(out val);
        if (el.ValueKind == JsonValueKind.String) return TryDec(el.GetString() ?? "", out val);
        return false;
    }
}
