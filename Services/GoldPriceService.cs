using System.Globalization;
using System.Text;
using System.Text.Json;
using ZaloBotHSCB.Models;

namespace ZaloBotHSCB.Services;

public sealed record GoldPriceItem(
    string Code,
    string DisplayName,
    decimal Buy,
    decimal Sell,
    decimal ChangeBuy,
    decimal ChangeSell,
    string Currency);

public sealed record GoldPriceSnapshot(
    string SourceName,
    string UpdatedLabel,
    decimal SjcBuy,
    decimal SjcSell,
    decimal SjcChangeBuy,
    decimal SjcChangeSell,
    decimal RingBuy,
    decimal RingSell,
    decimal RingChangeBuy,
    decimal RingChangeSell,
    decimal WorldBuyUsd,
    decimal WorldSellUsd,
    decimal WorldChangeUsd,
    IReadOnlyList<GoldPriceItem> Items);

public class GoldPriceService
{
    private const string VangTodayUrl = "https://www.vang.today/api/prices";
    private const string PnjGoldUrl = "https://edge-api.pnj.io/ecom-frontend/v1/get-gold-price?zone=00";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<GoldPriceService> _logger;

    public GoldPriceService(IHttpClientFactory httpClientFactory, ILogger<GoldPriceService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<GoldPriceSnapshot?> FetchSnapshotAsync(CancellationToken ct = default)
    {
        var vangToday = await TryFetchVangTodayAsync(ct);
        if (vangToday is not null)
            return vangToday;

        return await TryFetchPnjAsync(ct);
    }

    public async Task<string> GetGoldPriceReportAsync(BotConfigModel config, CancellationToken ct = default)
    {
        var snap = await FetchSnapshotAsync(ct);
        if (snap is null)
            return "⚠️ Hiện chưa lấy được dữ liệu giá vàng từ hệ thống (Vang.today / PNJ). Vui lòng thử lại sau ít phút.";

        var sb = new StringBuilder();
        sb.AppendLine("🪙 GIÁ VÀNG HÔM NAY");
        sb.AppendLine($"📅 Cập nhật: {snap.UpdatedLabel}");
        sb.AppendLine("───────────────");

        foreach (var item in snap.Items)
        {
            if (string.Equals(item.Currency, "USD", StringComparison.OrdinalIgnoreCase))
            {
                var worldDelta = FormatUsdDelta(item.ChangeSell != 0 ? item.ChangeSell : item.ChangeBuy);
                sb.AppendLine($"🌍 {item.DisplayName}");
                sb.AppendLine($"   • Mua/Bán: ${item.Buy.ToString("#,##0.##", CultureInfo.InvariantCulture)} - ${item.Sell.ToString("#,##0.##", CultureInfo.InvariantCulture)} /oz ({worldDelta})");
                continue;
            }

            var sellDelta = FormatVndDelta(item.ChangeSell != 0 ? item.ChangeSell : item.ChangeBuy);
            sb.AppendLine($"🔸 {item.DisplayName}");
            sb.AppendLine($"   • Mua: {FormatVnd(item.Buy)} | Bán: {FormatVnd(item.Sell)} đ/lượng");
            if (item.ChangeBuy != 0 || item.ChangeSell != 0)
                sb.AppendLine($"   • Biến động trong ngày: {sellDelta}");
        }

        sb.AppendLine("───────────────");
        sb.AppendLine($"💡 Nguồn: {snap.SourceName}");

        var hourStr = $"{Math.Clamp(config.GoldAlertHourVn, 0, 23):D2}:00";
        var alertStatus = config.EnableGoldPriceAlert
            ? $"🔔 Báo sáng tự động: Đang BẬT (gửi chủ bot lúc {hourStr} mỗi ngày)"
            : "🔕 Báo sáng tự động: Đang TẮT";
        sb.AppendLine(alertStatus);
        sb.Append("👉 Lệnh: /giavang | /giavang bat [giờ] | /giavang tat | /giavang test");
        return sb.ToString();
    }

    public string FormatScheduledMorningAlert(
        GoldPriceSnapshot snap,
        decimal prevSjcSell,
        decimal prevRingSell,
        DateTime vnNow)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"🌅 BẢN TIN GIÁ VÀNG SÁNG {vnNow:HH:mm dd/MM/yyyy}");
        sb.AppendLine($"🕒 Dữ liệu thị trường: {snap.UpdatedLabel}");
        sb.AppendLine("───────────────");

        if (snap.SjcSell > 0)
        {
            var sjcDailyDiff = snap.SjcSell - prevSjcSell;
            var sjcVsYesterday = prevSjcSell > 0
                ? $"So với sáng hôm trước: {FormatVndDelta(sjcDailyDiff)}"
                : $"Biến động phiên: {FormatVndDelta(snap.SjcChangeSell)}";

            sb.AppendLine("🏅 Vàng miếng SJC 9999:");
            sb.AppendLine($"   • Mua: {FormatVnd(snap.SjcBuy)} | Bán: {FormatVnd(snap.SjcSell)} đ/lượng");
            sb.AppendLine($"   • {sjcVsYesterday}");
        }

        if (snap.RingSell > 0)
        {
            var ringDailyDiff = snap.RingSell - prevRingSell;
            var ringVsYesterday = prevRingSell > 0
                ? $"So với sáng hôm trước: {FormatVndDelta(ringDailyDiff)}"
                : $"Biến động phiên: {FormatVndDelta(snap.RingChangeSell)}";

            sb.AppendLine("💍 Nhẫn tròn trơn 9999:");
            sb.AppendLine($"   • Mua: {FormatVnd(snap.RingBuy)} | Bán: {FormatVnd(snap.RingSell)} đ/lượng");
            sb.AppendLine($"   • {ringVsYesterday}");
        }

        if (snap.WorldSellUsd > 0)
        {
            sb.AppendLine($"🌍 Thế giới (XAU/USD): ${snap.WorldBuyUsd.ToString("#,##0.##", CultureInfo.InvariantCulture)} - ${snap.WorldSellUsd.ToString("#,##0.##", CultureInfo.InvariantCulture)} /oz ({FormatUsdDelta(snap.WorldChangeUsd)})");
        }

        sb.AppendLine("───────────────");
        sb.Append($"💡 Nguồn: {snap.SourceName} | Gõ /giavang để xem chi tiết các thương hiệu.");
        return sb.ToString();
    }

    private async Task<GoldPriceSnapshot?> TryFetchVangTodayAsync(CancellationToken ct)
    {
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(12));

            var client = _httpClientFactory.CreateClient("ExchangeRateClient");
            using var req = new HttpRequestMessage(HttpMethod.Get, VangTodayUrl);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");

            using var res = await client.SendAsync(req, reqCts.Token);
            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("Vang.today trả về HTTP {Status}", (int)res.StatusCode);
                return null;
            }

            var json = await res.Content.ReadAsStringAsync(reqCts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("success", out var okEl) || okEl.ValueKind != JsonValueKind.True)
                return null;

            if (!root.TryGetProperty("prices", out var prices) || prices.ValueKind != JsonValueKind.Object)
                return null;

            var timePart = root.TryGetProperty("time", out var tEl) ? tEl.GetString()?.Trim() : null;
            var datePart = root.TryGetProperty("date", out var dEl) ? dEl.GetString()?.Trim() : null;
            var updatedLabel = !string.IsNullOrWhiteSpace(timePart) || !string.IsNullOrWhiteSpace(datePart)
                ? $"{timePart} {datePart}".Trim()
                : DateTime.UtcNow.AddHours(7).ToString("HH:mm dd/MM/yyyy");

            var items = new List<GoldPriceItem>();

            var sjc = ReadVangTodayItem(prices, "SJL1L10", "Vàng miếng SJC 9999");
            if (sjc is not null) items.Add(sjc);

            var ring = ReadVangTodayItem(prices, "SJ9999", "Vàng nhẫn SJC 9999");
            if (ring is not null) items.Add(ring);

            var doji = ReadVangTodayItem(prices, "DOHCML", "DOJI TP.HCM") ?? ReadVangTodayItem(prices, "DOHNL", "DOJI Hà Nội");
            if (doji is not null) items.Add(doji);

            var pnj = ReadVangTodayItem(prices, "PQHN24NTT", "PNJ 24K") ?? ReadVangTodayItem(prices, "PQHNVM", "PNJ Hà Nội");
            if (pnj is not null) items.Add(pnj);

            var btmc = ReadVangTodayItem(prices, "BT9999NTT", "Bảo Tín 9999") ?? ReadVangTodayItem(prices, "BTSJC", "Bảo Tín SJC");
            if (btmc is not null) items.Add(btmc);

            var world = ReadVangTodayItem(prices, "XAUUSD", "Vàng thế giới (XAU/USD)");
            if (world is not null) items.Add(world);

            if (items.Count == 0)
                return null;

            return new GoldPriceSnapshot(
                SourceName: "Vang.today (SJC / DOJI / PNJ / BTMC)",
                UpdatedLabel: updatedLabel,
                SjcBuy: sjc?.Buy ?? 0,
                SjcSell: sjc?.Sell ?? 0,
                SjcChangeBuy: sjc?.ChangeBuy ?? 0,
                SjcChangeSell: sjc?.ChangeSell ?? 0,
                RingBuy: ring?.Buy ?? 0,
                RingSell: ring?.Sell ?? 0,
                RingChangeBuy: ring?.ChangeBuy ?? 0,
                RingChangeSell: ring?.ChangeSell ?? 0,
                WorldBuyUsd: world?.Buy ?? 0,
                WorldSellUsd: world?.Sell ?? 0,
                WorldChangeUsd: world?.ChangeSell ?? 0,
                Items: items);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không lấy được dữ liệu giá vàng từ Vang.today, thử nguồn PNJ dự phòng.");
            return null;
        }
    }

    private async Task<GoldPriceSnapshot?> TryFetchPnjAsync(CancellationToken ct)
    {
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(12));

            var client = _httpClientFactory.CreateClient("ExchangeRateClient");
            using var req = new HttpRequestMessage(HttpMethod.Get, PnjGoldUrl);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");

            using var res = await client.SendAsync(req, reqCts.Token);
            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("PNJ Gold API trả về HTTP {Status}", (int)res.StatusCode);
                return null;
            }

            var json = await res.Content.ReadAsStringAsync(reqCts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
                return null;

            var updatedLabel = root.TryGetProperty("updateDate", out var updEl) && updEl.ValueKind == JsonValueKind.String
                ? updEl.GetString()?.Trim() ?? DateTime.UtcNow.AddHours(7).ToString("HH:mm dd/MM/yyyy")
                : DateTime.UtcNow.AddHours(7).ToString("HH:mm dd/MM/yyyy");

            var targetCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SJC", "N24K", "24K" };
            var items = new List<GoldPriceItem>();
            GoldPriceItem? sjc = null;
            GoldPriceItem? ring = null;

            foreach (var row in dataEl.EnumerateArray())
            {
                var code = row.TryGetProperty("masp", out var cEl) ? cEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(code) || !targetCodes.Contains(code))
                    continue;

                var name = row.TryGetProperty("tensp", out var nEl) ? nEl.GetString()?.Trim() : code;
                var buy = TryReadDecimal(row, "giamua") * 10_000m;
                var sell = TryReadDecimal(row, "giaban") * 10_000m;
                if (buy <= 0 && sell <= 0)
                    continue;

                var item = new GoldPriceItem(code, name ?? code, buy, sell, 0, 0, "VND");
                items.Add(item);

                if (string.Equals(code, "SJC", StringComparison.OrdinalIgnoreCase))
                    sjc = item;
                else if (string.Equals(code, "N24K", StringComparison.OrdinalIgnoreCase))
                    ring = item;
            }

            if (items.Count == 0)
                return null;

            return new GoldPriceSnapshot(
                SourceName: "PNJ (TP.HCM)",
                UpdatedLabel: updatedLabel,
                SjcBuy: sjc?.Buy ?? 0,
                SjcSell: sjc?.Sell ?? 0,
                SjcChangeBuy: 0,
                SjcChangeSell: 0,
                RingBuy: ring?.Buy ?? 0,
                RingSell: ring?.Sell ?? 0,
                RingChangeBuy: 0,
                RingChangeSell: 0,
                WorldBuyUsd: 0,
                WorldSellUsd: 0,
                WorldChangeUsd: 0,
                Items: items);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không lấy được dữ liệu giá vàng từ PNJ dự phòng.");
            return null;
        }
    }

    private static GoldPriceItem? ReadVangTodayItem(JsonElement prices, string key, string displayName)
    {
        if (!prices.TryGetProperty(key, out var item) || item.ValueKind != JsonValueKind.Object)
            return null;

        var buy = TryReadDecimal(item, "buy");
        var sell = TryReadDecimal(item, "sell");
        if (buy <= 0 && sell <= 0)
            return null;

        var changeBuy = TryReadDecimal(item, "change_buy");
        var changeSell = TryReadDecimal(item, "change_sell");
        var currency = item.TryGetProperty("currency", out var curEl) && curEl.ValueKind == JsonValueKind.String
            ? curEl.GetString()?.Trim() ?? "VND"
            : "VND";

        return new GoldPriceItem(key, displayName, buy, sell, changeBuy, changeSell, currency);
    }

    private static decimal TryReadDecimal(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var el))
            return 0m;

        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d))
            return d;

        if (el.ValueKind == JsonValueKind.String &&
            decimal.TryParse(el.GetString()?.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
            return parsed;

        return 0m;
    }

    private static string FormatVnd(decimal amount) =>
        amount > 0 ? amount.ToString("#,##0", CultureInfo.InvariantCulture) : "—";

    private static string FormatVndDelta(decimal delta)
    {
        if (delta > 0)
            return $"🔺 +{delta.ToString("#,##0", CultureInfo.InvariantCulture)} đ";
        if (delta < 0)
            return $"🔻 -{Math.Abs(delta).ToString("#,##0", CultureInfo.InvariantCulture)} đ";
        return "➖ Đi ngang (0 đ)";
    }

    private static string FormatUsdDelta(decimal delta)
    {
        if (delta > 0)
            return $"🔺 +${delta.ToString("#,##0.##", CultureInfo.InvariantCulture)}";
        if (delta < 0)
            return $"🔻 -${Math.Abs(delta).ToString("#,##0.##", CultureInfo.InvariantCulture)}";
        return "➖ 0";
    }
}
