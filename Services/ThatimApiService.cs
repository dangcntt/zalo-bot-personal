using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ZaloBotHSCB.Models;

namespace ZaloBotHSCB.Services;

public class ThatimApiService
{
    private const string V2Url = "https://thatim.vn/api/v2";
    private const string ProductUrl = "https://thatim.vn/api/product";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PendingTtl = TimeSpan.FromMinutes(3);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ThatimApiService> _logger;

    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private List<ThatimServiceItem> _cachedServices = [];
    private DateTime _servicesCachedAtUtc = DateTime.MinValue;
    private List<ThatimProductItem> _cachedProducts = [];
    private DateTime _productsCachedAtUtc = DateTime.MinValue;

    private decimal? _cachedUsdVndSell;
    private DateTime _usdRateCachedAtUtc = DateTime.MinValue;

    private int _pendingSeq = 100;
    private readonly ConcurrentDictionary<string, PendingThatimAction> _pendingActions = new(StringComparer.OrdinalIgnoreCase);

    public ThatimApiService(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<ThatimApiService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    public string ResolveApiKey(BotConfigModel config)
    {
        if (!string.IsNullOrWhiteSpace(config.ThatimApiKey))
            return config.ThatimApiKey.Trim();

        var fromCfg = _configuration["ZaloBot:ThatimApiKey"]?.Trim();
        if (!string.IsNullOrWhiteSpace(fromCfg))
            return fromCfg;

        return Environment.GetEnvironmentVariable("THATIM_API_KEY")?.Trim() ?? string.Empty;
    }

    public async Task<string> HandleCommandAsync(
        BotConfigModel config,
        string chatId,
        string rawArgs,
        CancellationToken ct)
    {
        PurgeExpiredPending();

        var trimmed = (rawArgs ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed) ||
            trimmed.Equals("help", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("huongdan", StringComparison.OrdinalIgnoreCase) ||
            trimmed == "?")
        {
            return BuildHelpText(!string.IsNullOrWhiteSpace(ResolveApiKey(config)));
        }

        var apiKey = ResolveApiKey(config);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return
                "⚠️ Chưa cấu hình Thatim API Key.\n" +
                "• Cách 1: Dán key vào mục \"Thatim.vn API Key\" trên trang Quản trị Web Bot rồi bấm Lưu.\n" +
                "• Cách 2: Thêm biến môi trường THATIM_API_KEY (hoặc ZaloBot__ThatimApiKey) trên Render.";
        }

        var (sub, rest) = SplitFirstToken(trimmed);
        sub = sub.ToLowerInvariant();

        try
        {
            return sub switch
            {
                "sodu" or "balance" or "bal" => await HandleBalanceAsync(apiKey, ct),
                "dv" or "dichvu" or "services" or "service" => await HandleServicesAsync(apiKey, rest, ct),
                "sp" or "sanpham" or "product" or "products" => await HandleProductsAsync(apiKey, rest, ct),
                "don" or "status" or "trangthai" => await HandleOrderStatusAsync(apiKey, rest, ct),
                "baohanh" or "bh" or "refill" => await HandleRefillAsync(apiKey, rest, ct),
                "lichsu" or "history" or "ls" => await HandleHistoryAsync(apiKey, rest, ct),
                "dat" or "add" => await HandlePrepareOrderAsync(apiKey, chatId, rest, ct),
                "mua" or "buy" => await HandlePrepareBuyProductAsync(apiKey, chatId, rest, ct),
                "ok" or "xacnhan" or "confirm" => await HandleConfirmAsync(apiKey, chatId, rest, ct),
                "huy" or "cancel" => HandleCancelPending(chatId, rest),
                "reload" or "refresh" => HandleReloadCache(),
                _ => $"⚠️ Không rõ lệnh `/thatim {sub}`.\n\n{BuildHelpText(true)}"
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi xử lý lệnh /thatim {Sub}", sub);
            return "⚠️ Kết nối tới máy chủ thatim.vn bị gián đoạn hoặc timeout. Vui lòng thử lại sau ít giây.";
        }
    }

    private async Task<string> HandleBalanceAsync(string apiKey, CancellationToken ct)
    {
        using var doc = await PostV2Async(new Dictionary<string, string>
        {
            ["key"] = apiKey,
            ["action"] = "balance"
        }, ct);

        if (TryGetApiError(doc.RootElement, out var err))
            return $"⚠️ Thatim.vn báo lỗi: {err}";

        var bal = ReadDecimal(doc.RootElement, "balance");
        var currency = ReadString(doc.RootElement, "currency", "USD");
        var usdVnd = await TryGetUsdVndRateAsync(ct);

        var sb = new StringBuilder();
        sb.AppendLine("💳 SỐ DƯ TÀI KHOẢN THATIM.VN");
        sb.AppendLine($"• Hiện có: {bal:N4} {currency}");
        if (usdVnd.HasValue && currency.Equals("USD", StringComparison.OrdinalIgnoreCase))
        {
            var estVnd = bal * usdVnd.Value;
            sb.AppendLine($"• Quy đổi tham khảo: ~{estVnd:N0} VNĐ (1 USD ≈ {usdVnd.Value:N0}đ)");
        }
        return sb.ToString().TrimEnd();
    }

    private async Task<string> HandleServicesAsync(string apiKey, string query, CancellationToken ct)
    {
        var services = await GetServicesCachedAsync(apiKey, ct);
        if (services.Count == 0)
            return "⚠️ Không lấy được danh sách dịch vụ từ thatim.vn.";

        var q = (query ?? string.Empty).Trim();
        if (int.TryParse(q, out var exactId))
        {
            var found = services.FirstOrDefault(x => x.ServiceId == exactId);
            if (found is null)
                return $"⚠️ Không tìm thấy dịch vụ mã #{exactId} trong {services.Count} dịch vụ hiện có.";

            var refillText = found.Refill ? "Có bảo hành" : "Không bảo hành";
            var cancelText = found.Cancel ? "Hỗ trợ hủy" : "Không hủy";
            return
                $"📦 CHI TIẾT DỊCH VỤ #{found.ServiceId}\n" +
                $"• Danh mục: {found.Category}\n" +
                $"• Tên: {found.Name}\n" +
                $"• Giá: ${found.Rate:N4} / 1.000 lượt\n" +
                $"• Min – Max: {found.Min:N0} – {found.Max:N0}\n" +
                $"• Chính sách: {refillText} | {cancelText}\n\n" +
                $"👉 Đặt nhanh: /thatim dat {found.ServiceId} <link> <số_lượng>";
        }

        IEnumerable<ThatimServiceItem> matches = services;
        if (!string.IsNullOrWhiteSpace(q))
        {
            var terms = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            matches = services.Where(s =>
                terms.All(t =>
                    s.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                    s.Category.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                    s.ServiceId.ToString(CultureInfo.InvariantCulture).Contains(t, StringComparison.OrdinalIgnoreCase)));
        }

        var list = matches.Take(10).ToList();
        var totalMatched = matches.Count();
        if (list.Count == 0)
            return $"🔍 Không tìm thấy dịch vụ nào khớp `{q}` (tổng kho {services.Count} dịch vụ).";

        var sb = new StringBuilder();
        sb.AppendLine(string.IsNullOrWhiteSpace(q)
            ? $"📋 DANH SÁCH DỊCH VỤ (Hiển thị 10/{services.Count})"
            : $"🔍 KẾT QUẢ DỊCH VỤ `{q}` ({list.Count}/{totalMatched})");

        foreach (var item in list)
        {
            var shortName = Truncate(item.Name, 95);
            sb.AppendLine($"• #{item.ServiceId} | ${item.Rate:0.####}/1k | {item.Min:N0}–{item.Max:N0}");
            sb.AppendLine($"  {shortName}");
        }

        if (totalMatched > list.Count)
            sb.AppendLine($"… còn {totalMatched - list.Count} dịch vụ khác, hãy gõ từ khóa cụ thể hơn.");
        sb.AppendLine("👉 Xem chi tiết: /thatim dv <id> | Đặt đơn: /thatim dat <id> <link> <sl>");
        return TruncateZalo(sb.ToString().TrimEnd());
    }

    private async Task<string> HandleProductsAsync(string apiKey, string query, CancellationToken ct)
    {
        var products = await GetProductsCachedAsync(apiKey, ct);
        if (products.Count == 0)
            return "⚠️ Không lấy được danh mục tài khoản Premium từ thatim.vn.";

        var q = (query ?? string.Empty).Trim();
        if (int.TryParse(q, out var exactId))
        {
            var found = products.FirstOrDefault(x => x.Id == exactId);
            if (found is null)
                return $"⚠️ Không tìm thấy sản phẩm mã #{exactId}.";

            var sbDetail = new StringBuilder();
            sbDetail.AppendLine($"🎁 SẢN PHẨM #{found.Id}: {found.Name}");
            if (!string.IsNullOrWhiteSpace(found.Note))
                sbDetail.AppendLine($"• Mô tả: {Truncate(found.Note, 180)}");
            sbDetail.AppendLine($"• Trạng thái: {found.Status}");
            sbDetail.AppendLine("• Các gói thời hạn:");

            var activeCycles = found.Cycles.Where(c => c.IsActive).ToList();
            if (activeCycles.Count == 0)
            {
                sbDetail.AppendLine($"  (Giá gốc tham khảo: {found.MinPriceVnd:N0}đ)");
            }
            else
            {
                foreach (var c in activeCycles)
                {
                    var notePart = string.IsNullOrWhiteSpace(c.Note) ? string.Empty : $" — {Truncate(c.Note, 65)}";
                    sbDetail.AppendLine($"  - cycle `{c.Cycle}` ngày: {c.PriceVnd:N0}đ ({c.DeliveryType}){notePart}");
                }
            }

            sbDetail.AppendLine($"👉 Mua gói: /thatim mua {found.Id} <cycle> [ghi_chú]");
            return TruncateZalo(sbDetail.ToString().TrimEnd());
        }

        IEnumerable<ThatimProductItem> matches = products;
        if (!string.IsNullOrWhiteSpace(q))
        {
            var terms = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            matches = products.Where(p =>
                terms.All(t =>
                    p.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                    p.Slug.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                    p.Id.ToString(CultureInfo.InvariantCulture).Contains(t, StringComparison.OrdinalIgnoreCase)));
        }

        var list = matches.Take(12).ToList();
        if (list.Count == 0)
            return $"🔍 Không tìm thấy sản phẩm Premium nào khớp `{q}`.";

        var sb = new StringBuilder();
        sb.AppendLine($"🛍️ KHO TÀI KHOẢN PREMIUM ({list.Count}/{products.Count})");
        foreach (var p in list)
        {
            var minPrice = p.Cycles.Where(c => c.IsActive).Select(c => c.PriceVnd).DefaultIfEmpty(p.MinPriceVnd).Min();
            sb.AppendLine($"• #{p.Id} — {p.Name} (từ {minPrice:N0}đ) [{p.Status}]");
        }
        sb.AppendLine("👉 Xem các gói ngày & giá: /thatim sp <id>");
        return TruncateZalo(sb.ToString().TrimEnd());
    }

    private async Task<string> HandleOrderStatusAsync(string apiKey, string orderArg, CancellationToken ct)
    {
        var cleaned = NormalizeCsvIds(orderArg);
        if (string.IsNullOrWhiteSpace(cleaned))
            return "⚠️ Thiếu mã đơn. Ví dụ: `/thatim don 12345` hoặc `/thatim don 12345,12346`";

        var form = new Dictionary<string, string>
        {
            ["key"] = apiKey,
            ["action"] = "status"
        };
        if (cleaned.Contains(','))
            form["orders"] = cleaned;
        else
            form["order"] = cleaned;

        using var doc = await PostV2Async(form, ct);
        if (TryGetApiError(doc.RootElement, out var err))
            return $"⚠️ Lỗi tra đơn: {err}";

        var sb = new StringBuilder();
        sb.AppendLine("📦 TRẠNG THÁI ĐƠN SEEDING");

        if (!cleaned.Contains(','))
        {
            AppendSingleOrderStatus(sb, cleaned, doc.RootElement);
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object && TryGetApiError(prop.Value, out var itemErr))
                    sb.AppendLine($"• #{prop.Name}: ⚠️ {itemErr}");
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                    AppendSingleOrderStatus(sb, prop.Name, prop.Value);
            }
        }

        return TruncateZalo(sb.ToString().TrimEnd());
    }

    private async Task<string> HandleRefillAsync(string apiKey, string orderArg, CancellationToken ct)
    {
        var cleaned = NormalizeCsvIds(orderArg);
        if (string.IsNullOrWhiteSpace(cleaned))
            return "⚠️ Thiếu mã đơn cần bảo hành. Ví dụ: `/thatim baohanh 12345`";

        var form = new Dictionary<string, string>
        {
            ["key"] = apiKey,
            ["action"] = "refill"
        };
        if (cleaned.Contains(','))
            form["orders"] = cleaned;
        else
            form["order"] = cleaned;

        using var doc = await PostV2Async(form, ct);
        if (TryGetApiError(doc.RootElement, out var err))
            return $"⚠️ Yêu cầu bảo hành thất bại: {err}";

        return $"♻️ Đã gửi yêu cầu bảo hành cho đơn `{cleaned}`.\nKết quả: `{doc.RootElement.GetRawText()}`";
    }

    private async Task<string> HandleHistoryAsync(string apiKey, string idsArg, CancellationToken ct)
    {
        var url = $"{ProductUrl}?key={Uri.EscapeDataString(apiKey)}&action=history";
        var ids = NormalizeCsvIds(idsArg);
        if (!string.IsNullOrWhiteSpace(ids))
            url += $"&ids={Uri.EscapeDataString(ids)}";

        using var doc = await GetJsonAsync(url, ct);
        if (TryGetApiError(doc.RootElement, out var err))
            return $"⚠️ Không lấy được lịch sử mua: {err}";

        JsonElement listElem = doc.RootElement;
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("data", out var dataProp))
        {
            listElem = dataProp;
        }

        if (listElem.ValueKind != JsonValueKind.Array || listElem.GetArrayLength() == 0)
            return "📭 Hiện chưa có lịch sử đơn mua tài khoản Premium nào.";

        var sb = new StringBuilder();
        sb.AppendLine("🧾 LỊCH SỬ MUA TÀI KHOẢN PREMIUM (Gần nhất)");
        var count = 0;
        foreach (var item in listElem.EnumerateArray())
        {
            if (count++ >= 8) break;
            var id = ReadString(item, "id", "?");
            var product = ReadString(item, "product_name", ReadString(item, "name", ReadString(item, "product", "Sản phẩm")));
            var status = ReadString(item, "status", "?");
            var price = ReadDecimal(item, "price");
            var created = ReadString(item, "created_at", string.Empty);
            sb.AppendLine($"• #{id} | {Truncate(product, 60)} | {price:N0}đ | {status} {created}".Trim());
        }
        return TruncateZalo(sb.ToString().TrimEnd());
    }

    private async Task<string> HandlePrepareOrderAsync(string apiKey, string chatId, string rest, CancellationToken ct)
    {
        var tokens = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length < 3 ||
            !int.TryParse(tokens[0], out var serviceId) ||
            !int.TryParse(tokens[2], out var quantity) ||
            quantity <= 0)
        {
            return
                "⚠️ Sai cú pháp đặt đơn Seeding.\n" +
                "👉 Đúng chuẩn: `/thatim dat <serviceId> <link> <số_lượng>`\n" +
                "Ví dụ: `/thatim dat 188 https://youtu.be/abc 100`";
        }

        var link = tokens[1];
        if (!Uri.TryCreate(link, UriKind.Absolute, out _))
            return "⚠️ Link đặt đơn chưa đúng định dạng URL (`https://...`).";

        var services = await GetServicesCachedAsync(apiKey, ct);
        var svc = services.FirstOrDefault(x => x.ServiceId == serviceId);
        if (svc is null)
            return $"⚠️ Không tìm thấy dịch vụ #{serviceId}. Hãy kiểm tra lại bằng `/thatim dv <từ khóa>`.";

        if (quantity < svc.Min || quantity > svc.Max)
            return $"⚠️ Số lượng `{quantity:N0}` nằm ngoài giới hạn của dịch vụ #{serviceId} (`{svc.Min:N0}` – `{svc.Max:N0}`).";

        var estUsd = (svc.Rate / 1000m) * quantity;
        var usdVnd = await TryGetUsdVndRateAsync(ct);
        var estVndLine = usdVnd.HasValue ? $" (~{estUsd * usdVnd.Value:N0}đ)" : string.Empty;

        var code = CreatePendingCode(new PendingThatimAction
        {
            Kind = PendingKind.AddSeedingOrder,
            ChatId = chatId,
            ServiceId = serviceId,
            Link = link,
            Quantity = quantity,
            ExpiresAtUtc = DateTime.UtcNow.Add(PendingTtl)
        });

        return
            $"⏳ XÁC NHẬN ĐẶT ĐƠN SEEDING ({code})\n" +
            $"• Dịch vụ: #{svc.ServiceId} — {Truncate(svc.Name, 90)}\n" +
            $"• Link: {link}\n" +
            $"• Số lượng: {quantity:N0}\n" +
            $"• Chi phí dự kiến: ~${estUsd:N4} USD{estVndLine}\n\n" +
            $"👉 Nhắn `/thatim ok {code}` trong 3 phút để chạy đơn (hoặc `/thatim huy {code}`).";
    }

    private async Task<string> HandlePrepareBuyProductAsync(string apiKey, string chatId, string rest, CancellationToken ct)
    {
        var tokens = rest.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length < 2 ||
            !int.TryParse(tokens[0], out var productId) ||
            !int.TryParse(tokens[1], out var cycleDays))
        {
            return
                "⚠️ Sai cú pháp mua sản phẩm Premium.\n" +
                "👉 Đúng chuẩn: `/thatim mua <productId> <cycle_ngay> [email/ghi_chú]`\n" +
                "Ví dụ: `/thatim mua 6 30 gmail_can_nang_cap@gmail.com`";
        }

        var note = tokens.Length >= 3 ? tokens[2] : string.Empty;
        var products = await GetProductsCachedAsync(apiKey, ct);
        var prod = products.FirstOrDefault(x => x.Id == productId);
        if (prod is null)
            return $"⚠️ Không tìm thấy sản phẩm #{productId}. Hãy kiểm tra bằng `/thatim sp`.";

        var cycle = prod.Cycles.FirstOrDefault(c => c.IsActive && (c.Cycle == cycleDays || c.CycleId == cycleDays));
        if (cycle is null)
        {
            var available = string.Join(", ", prod.Cycles.Where(c => c.IsActive).Select(c => $"{c.Cycle}"));
            return $"⚠️ Sản phẩm #{productId} không có gói cycle `{cycleDays}`. Các gói đang mở: `{available}`. Gõ `/thatim sp {productId}` để xem giá.";
        }

        var code = CreatePendingCode(new PendingThatimAction
        {
            Kind = PendingKind.BuyProduct,
            ChatId = chatId,
            ProductId = productId,
            Cycle = cycle.Cycle,
            Note = note,
            ExpiresAtUtc = DateTime.UtcNow.Add(PendingTtl)
        });

        var noteDisplay = string.IsNullOrWhiteSpace(note) ? "(trống)" : note;
        return
            $"⏳ XÁC NHẬN MUA TÀI KHOẢN PREMIUM ({code})\n" +
            $"• Sản phẩm: #{prod.Id} — {prod.Name}\n" +
            $"• Gói thời hạn: {cycle.Cycle} ngày ({cycle.DeliveryType})\n" +
            $"• Giá niêm yết: {cycle.PriceVnd:N0} VNĐ\n" +
            $"• Ghi chú gửi kèm: {noteDisplay}\n\n" +
            $"👉 Nhắn `/thatim ok {code}` trong 3 phút để thanh toán & mua (hoặc `/thatim huy {code}`).";
    }

    private async Task<string> HandleConfirmAsync(string apiKey, string chatId, string codeArg, CancellationToken ct)
    {
        var code = (codeArg ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code))
            return "⚠️ Thiếu mã xác nhận. Ví dụ: `/thatim ok T101`";

        if (!_pendingActions.TryGetValue(code, out var pending))
            return $"⚠️ Mã `{code}` không tồn tại hoặc đã hết hạn (3 phút).";

        if (!string.Equals(pending.ChatId, chatId, StringComparison.Ordinal))
            return "🔒 Mã xác nhận không thuộc phiên chat này.";

        if (DateTime.UtcNow > pending.ExpiresAtUtc)
        {
            _pendingActions.TryRemove(code, out _);
            return $"⌛ Mã `{code}` đã hết hạn. Vui lòng tạo lại lệnh mới.";
        }

        if (!_pendingActions.TryRemove(code, out _))
            return $"⚠️ Mã `{code}` đã được xử lý trước đó.";

        if (pending.Kind == PendingKind.AddSeedingOrder)
        {
            using var doc = await PostV2Async(new Dictionary<string, string>
            {
                ["key"] = apiKey,
                ["action"] = "add",
                ["service"] = pending.ServiceId.ToString(CultureInfo.InvariantCulture),
                ["link"] = pending.Link,
                ["quantity"] = pending.Quantity.ToString(CultureInfo.InvariantCulture)
            }, ct);

            if (TryGetApiError(doc.RootElement, out var err))
                return $"❌ Tạo đơn thất bại ({code}): {err}";

            var orderId = ReadString(doc.RootElement, "order", doc.RootElement.GetRawText());
            return
                $"✅ TẠO ĐƠN THÀNH CÔNG!\n" +
                $"• Mã đơn Thatim: `{orderId}`\n" +
                $"• Dịch vụ: #{pending.ServiceId} | SL: {pending.Quantity:N0}\n" +
                $"👉 Kiểm tra tiến độ: `/thatim don {orderId}`";
        }

        var buyUrl =
            $"{ProductUrl}?key={Uri.EscapeDataString(apiKey)}&action=buy" +
            $"&product={pending.ProductId}&cycle={pending.Cycle}&note={Uri.EscapeDataString(pending.Note)}";
        using var buyDoc = await GetJsonAsync(buyUrl, ct);
        if (TryGetApiError(buyDoc.RootElement, out var buyErr))
            return $"❌ Mua sản phẩm thất bại ({code}): {buyErr}";

        return $"✅ ĐÃ GỬI LỆNH MUA THÀNH CÔNG!\n• Phản hồi hệ thống: `{Truncate(buyDoc.RootElement.GetRawText(), 600)}`\n👉 Xem lại đơn: `/thatim lichsu`";
    }

    private string HandleCancelPending(string chatId, string codeArg)
    {
        var code = (codeArg ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code))
            return "⚠️ Nhập mã cần hủy, ví dụ: `/thatim huy T101`";

        if (_pendingActions.TryGetValue(code, out var pending) &&
            string.Equals(pending.ChatId, chatId, StringComparison.Ordinal) &&
            _pendingActions.TryRemove(code, out _))
        {
            return $"🗑️ Đã hủy lệnh chờ xác nhận `{code}`.";
        }

        return $"⚠️ Không tìm thấy mã chờ `{code}`.";
    }

    private string HandleReloadCache()
    {
        _servicesCachedAtUtc = DateTime.MinValue;
        _productsCachedAtUtc = DateTime.MinValue;
        return "🔄 Đã làm mới bộ đệm danh sách dịch vụ và sản phẩm Thatim.vn.";
    }

    private async Task<List<ThatimServiceItem>> GetServicesCachedAsync(string apiKey, CancellationToken ct)
    {
        if (_cachedServices.Count > 0 && DateTime.UtcNow - _servicesCachedAtUtc < CacheTtl)
            return _cachedServices;

        await _cacheLock.WaitAsync(ct);
        try
        {
            if (_cachedServices.Count > 0 && DateTime.UtcNow - _servicesCachedAtUtc < CacheTtl)
                return _cachedServices;

            using var doc = await PostV2Async(new Dictionary<string, string>
            {
                ["key"] = apiKey,
                ["action"] = "services"
            }, ct);

            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return _cachedServices;

            var list = new List<ThatimServiceItem>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                list.Add(new ThatimServiceItem
                {
                    ServiceId = ReadInt(el, "service"),
                    Name = ReadString(el, "name"),
                    Category = ReadString(el, "category"),
                    Rate = ReadDecimal(el, "rate"),
                    Min = ReadInt(el, "min"),
                    Max = ReadInt(el, "max"),
                    Refill = ReadBool(el, "refill"),
                    Cancel = ReadBool(el, "cancel")
                });
            }

            _cachedServices = list;
            _servicesCachedAtUtc = DateTime.UtcNow;
            return _cachedServices;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private async Task<List<ThatimProductItem>> GetProductsCachedAsync(string apiKey, CancellationToken ct)
    {
        if (_cachedProducts.Count > 0 && DateTime.UtcNow - _productsCachedAtUtc < CacheTtl)
            return _cachedProducts;

        await _cacheLock.WaitAsync(ct);
        try
        {
            if (_cachedProducts.Count > 0 && DateTime.UtcNow - _productsCachedAtUtc < CacheTtl)
                return _cachedProducts;

            var url = $"{ProductUrl}?key={Uri.EscapeDataString(apiKey)}&action=category";
            using var doc = await GetJsonAsync(url, ct);

            var dataArr = doc.RootElement;
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("data", out var dataProp))
            {
                dataArr = dataProp;
            }

            if (dataArr.ValueKind != JsonValueKind.Array)
                return _cachedProducts;

            var list = new List<ThatimProductItem>();
            foreach (var el in dataArr.EnumerateArray())
            {
                var prod = new ThatimProductItem
                {
                    Id = ReadInt(el, "id"),
                    Name = ReadString(el, "name"),
                    Slug = ReadString(el, "slug"),
                    Status = ReadString(el, "status", "selling"),
                    Note = StripHtml(ReadString(el, "note")),
                    MinPriceVnd = ReadDecimal(el, "price")
                };

                if (el.TryGetProperty("time_data", out var cyclesProp) && cyclesProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in cyclesProp.EnumerateArray())
                    {
                        prod.Cycles.Add(new ThatimCycleItem
                        {
                            Cycle = ReadInt(c, "cycle"),
                            CycleId = ReadInt(c, "cycle_id"),
                            PriceVnd = ReadDecimal(c, "price"),
                            DeliveryType = ReadString(c, "delivery_type", "manual"),
                            Note = ReadString(c, "note"),
                            IsActive = ReadBool(c, "is_active", true)
                        });
                    }
                }

                list.Add(prod);
            }

            _cachedProducts = list;
            _productsCachedAtUtc = DateTime.UtcNow;
            return _cachedProducts;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private async Task<JsonDocument> PostV2Async(Dictionary<string, string> form, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("ThatimClient");
        using var content = new FormUrlEncodedContent(form);
        using var resp = await client.PostAsync(V2Url, content, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return JsonDocument.Parse(body);
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("ThatimClient");
        using var resp = await client.GetAsync(url, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return JsonDocument.Parse(body);
    }

    private async Task<decimal?> TryGetUsdVndRateAsync(CancellationToken ct)
    {
        if (_cachedUsdVndSell.HasValue && DateTime.UtcNow - _usdRateCachedAtUtc < TimeSpan.FromHours(4))
            return _cachedUsdVndSell;

        try
        {
            var client = _httpClientFactory.CreateClient("ExchangeRateClient");
            using var xmlStream = await client.GetStreamAsync("https://portal.vietcombank.com.vn/Usercontrols/TVPortal.TyGia/pXML.aspx", ct);
            var doc = await XDocument.LoadAsync(xmlStream, LoadOptions.None, ct);
            var usd = doc.Root?.Elements("Exrate")
                .FirstOrDefault(e => string.Equals(e.Attribute("CurrencyCode")?.Value?.Trim(), "USD", StringComparison.OrdinalIgnoreCase));
            var sellRaw = usd?.Attribute("Sell")?.Value?.Replace(",", "").Trim();
            if (decimal.TryParse(sellRaw, NumberStyles.Any, CultureInfo.InvariantCulture, out var rate) && rate > 0)
            {
                _cachedUsdVndSell = rate;
                _usdRateCachedAtUtc = DateTime.UtcNow;
                return rate;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Không lấy được tỷ giá USD VCB cho /thatim");
        }

        return _cachedUsdVndSell;
    }

    private string CreatePendingCode(PendingThatimAction action)
    {
        var next = Interlocked.Increment(ref _pendingSeq);
        var code = $"T{next}";
        _pendingActions[code] = action;
        return code;
    }

    private void PurgeExpiredPending()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _pendingActions)
        {
            if (now > kv.Value.ExpiresAtUtc)
                _pendingActions.TryRemove(kv.Key, out _);
        }
    }

    private static void AppendSingleOrderStatus(StringBuilder sb, string id, JsonElement obj)
    {
        var status = ReadString(obj, "status", "?");
        var remains = ReadString(obj, "remains", "0");
        var startCount = ReadString(obj, "start_count", "0");
        var charge = ReadString(obj, "charge", "0");
        var currency = ReadString(obj, "currency", "USD");
        sb.AppendLine($"• Đơn #{id}: {status} | Đã trừ: {charge} {currency} | Start: {startCount} | Còn lại: {remains}");
    }

    private static bool TryGetApiError(JsonElement root, out string error)
    {
        error = string.Empty;
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind != JsonValueKind.Null)
        {
            var txt = errProp.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(txt))
            {
                error = txt;
                return true;
            }
        }

        if (root.TryGetProperty("status", out var statusProp) &&
            statusProp.ValueKind == JsonValueKind.String &&
            statusProp.GetString()?.Equals("error", StringComparison.OrdinalIgnoreCase) == true)
        {
            error = ReadString(root, "message", ReadString(root, "msg", "Lỗi không xác định"));
            return true;
        }

        return false;
    }

    private static string BuildHelpText(bool hasKey)
    {
        var statusLine = hasKey ? "🟢 API Key đã sẵn sàng" : "🔴 Chưa gắn API Key";
        return
            $"🤖 TRỢ LÝ THATIM.VN ({statusLine})\n" +
            "• /thatim sodu — Xem số dư tài khoản\n" +
            "• /thatim dv <từ_khóa | id> — Tìm/xem dịch vụ Seeding\n" +
            "• /thatim sp [từ_khóa | id] — Xem kho tài khoản Premium\n" +
            "• /thatim don <id[,id2]> — Kiểm tra trạng thái đơn\n" +
            "• /thatim baohanh <id[,id2]> — Gửi bảo hành đơn (refill)\n" +
            "• /thatim lichsu — Xem lịch sử mua tài khoản\n" +
            "• /thatim dat <id> <link> <sl> — Đặt đơn Seeding (xác nhận 2 bước)\n" +
            "• /thatim mua <id> <cycle> [ghi_chú] — Mua TK Premium (xác nhận 2 bước)\n" +
            "• /thatim ok <mã> | /thatim huy <mã> — Duyệt hoặc hủy lệnh chờ\n" +
            "• /thatim reload — Tải lại danh sách dịch vụ mới nhất";
    }

    private static (string First, string Remainder) SplitFirstToken(string input)
    {
        var idx = input.IndexOf(' ');
        if (idx < 0)
            return (input, string.Empty);
        return (input[..idx].Trim(), input[(idx + 1)..].Trim());
    }

    private static string NormalizeCsvIds(string input)
    {
        var parts = (input ?? string.Empty)
            .Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p.All(char.IsDigit));
        return string.Join(",", parts);
    }

    private static string Truncate(string? value, int maxLen)
    {
        var s = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= maxLen ? s : s[..(maxLen - 1)] + "…";
    }

    private static string TruncateZalo(string text) =>
        text.Length <= 1850 ? text : text[..1820] + "\n… (đã rút gọn cho vừa tin nhắn Zalo)";

    private static string StripHtml(string? html) =>
        string.IsNullOrWhiteSpace(html) ? string.Empty : Regex.Replace(html, "<[^>]+>", " ").Replace("&nbsp;", " ").Trim();

    private static string ReadString(JsonElement el, string prop, string fallback = "")
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val))
            return fallback;
        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString() ?? fallback,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => val.ToString(),
            _ => fallback
        };
    }

    private static int ReadInt(JsonElement el, string prop, int fallback = 0)
    {
        var s = ReadString(el, prop);
        if (int.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var i))
            return i;
        if (decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
            return (int)d;
        return fallback;
    }

    private static decimal ReadDecimal(JsonElement el, string prop, decimal fallback = 0m)
    {
        var s = ReadString(el, prop);
        return decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : fallback;
    }

    private static bool ReadBool(JsonElement el, string prop, bool fallback = false)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val))
            return fallback;
        return val.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => val.TryGetInt32(out var n) && n != 0,
            JsonValueKind.String => bool.TryParse(val.GetString(), out var b) ? b : val.GetString() == "1",
            _ => fallback
        };
    }

    private sealed class ThatimServiceItem
    {
        public int ServiceId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public decimal Rate { get; set; }
        public int Min { get; set; }
        public int Max { get; set; }
        public bool Refill { get; set; }
        public bool Cancel { get; set; }
    }

    private sealed class ThatimProductItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Slug { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string Note { get; set; } = string.Empty;
        public decimal MinPriceVnd { get; set; }
        public List<ThatimCycleItem> Cycles { get; } = [];
    }

    private sealed class ThatimCycleItem
    {
        public int Cycle { get; set; }
        public int CycleId { get; set; }
        public decimal PriceVnd { get; set; }
        public string DeliveryType { get; set; } = string.Empty;
        public string Note { get; set; } = string.Empty;
        public bool IsActive { get; set; }
    }

    private enum PendingKind
    {
        AddSeedingOrder,
        BuyProduct
    }

    private sealed class PendingThatimAction
    {
        public PendingKind Kind { get; set; }
        public string ChatId { get; set; } = string.Empty;
        public int ServiceId { get; set; }
        public string Link { get; set; } = string.Empty;
        public int Quantity { get; set; }
        public int ProductId { get; set; }
        public int Cycle { get; set; }
        public string Note { get; set; } = string.Empty;
        public DateTime ExpiresAtUtc { get; set; }
    }
}
