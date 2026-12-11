using System.Text;
using System.Xml.Linq;

namespace ZaloBotHSCB.Services;

public class ExchangeRateService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ExchangeRateService> _logger;

    public ExchangeRateService(IHttpClientFactory httpClientFactory, ILogger<ExchangeRateService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<string> GetExchangeRatesAsync(CancellationToken ct = default)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("ExchangeRateClient");
            using var xmlStream = await client.GetStreamAsync("https://portal.vietcombank.com.vn/Usercontrols/TVPortal.TyGia/pXML.aspx", ct);
            var doc = await XDocument.LoadAsync(xmlStream, LoadOptions.None, ct);

            var dateTime = doc.Root?.Element("DateTime")?.Value ?? DateTime.Now.ToString("dd/MM/yyyy HH:mm");
            var rates = doc.Root?.Elements("Exrate");

            if (rates == null || !rates.Any())
            {
                return "⚠️ Không thể lấy thông tin tỷ giá từ Vietcombank lúc này.";
            }

            var sb = new StringBuilder();
            sb.AppendLine("💱 TỶ GIÁ NGOẠI TỆ VIETCOMBANK");
            sb.AppendLine($"📅 Cập nhật: {dateTime.Trim()}");
            sb.AppendLine("───────────────");

            var popularCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "USD", "EUR", "GBP", "JPY", "AUD", "SGD", "CAD", "CHF", "CNY", "KRW"
            };

            foreach (var elem in rates)
            {
                var code = elem.Attribute("CurrencyCode")?.Value?.Trim();
                var name = elem.Attribute("CurrencyName")?.Value?.Trim();
                var buy = elem.Attribute("Buy")?.Value?.Trim();
                var transfer = elem.Attribute("Transfer")?.Value?.Trim();
                var sell = elem.Attribute("Sell")?.Value?.Trim();

                if (!string.IsNullOrEmpty(code) && popularCodes.Contains(code))
                {
                    sb.AppendLine($"🔹 {code} ({name})");
                    if (!string.IsNullOrEmpty(buy) && buy != "0") sb.AppendLine($"   • Mua TM: {buy} VNĐ");
                    if (!string.IsNullOrEmpty(transfer) && transfer != "0") sb.AppendLine($"   • Mua CK: {transfer} VNĐ");
                    if (!string.IsNullOrEmpty(sell) && sell != "0") sb.AppendLine($"   • Bán: {sell} VNĐ");
                }
            }

            sb.AppendLine("───────────────");
            sb.AppendLine("💡 Nguồn: Vietcombank (VCB)");

            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi tra cứu tỷ giá ngoại tệ");
            return "⚠️ Đã xảy ra lỗi khi kết nối máy chủ tỷ giá. Vui lòng thử lại sau.";
        }
    }
}
