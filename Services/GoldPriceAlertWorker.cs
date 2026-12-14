namespace ZaloBotHSCB.Services;

public class GoldPriceAlertWorker : BackgroundService
{
    private readonly BotMongoContext _db;
    private readonly GoldPriceService _goldPrice;
    private readonly ZaloBotClient _zaloClient;
    private readonly ILogger<GoldPriceAlertWorker> _logger;

    public GoldPriceAlertWorker(
        BotMongoContext db,
        GoldPriceService goldPrice,
        ZaloBotClient zaloClient,
        ILogger<GoldPriceAlertWorker> logger)
    {
        _db = db;
        _goldPrice = goldPrice;
        _zaloClient = zaloClient;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var config = await _db.GetOrSeedConfigAsync(stoppingToken);
                var vnNow = DateTime.UtcNow.AddHours(7);
                var todayStr = vnNow.ToString("yyyy-MM-dd");
                var targetHour = Math.Clamp(config.GoldAlertHourVn, 0, 23);

                var withinMorningWindow = vnNow.Hour >= targetHour && vnNow.Hour < Math.Min(targetHour + 4, 24);
                var alreadySentToday = string.Equals(config.LastGoldAlertDateVn, todayStr, StringComparison.Ordinal);

                if (config.EnableGoldPriceAlert &&
                    withinMorningWindow &&
                    !alreadySentToday &&
                    !string.IsNullOrWhiteSpace(config.BotToken) &&
                    !string.IsNullOrWhiteSpace(config.AdminZaloChatId))
                {
                    var snap = await _goldPrice.FetchSnapshotAsync(stoppingToken);
                    if (snap is null)
                    {
                        _logger.LogWarning("Không lấy được dữ liệu giá vàng cho bản tin sáng {Date}, sẽ thử lại ở chu kỳ sau.", todayStr);
                    }
                    else
                    {
                        var alertMsg = _goldPrice.FormatScheduledMorningAlert(
                            snap,
                            config.LastGoldSjcSellVnd,
                            config.LastGoldRingSellVnd,
                            vnNow);

                        var (ok, err) = await _zaloClient.SendMessageAsync(
                            config.BotToken,
                            config.AdminZaloChatId.Trim(),
                            alertMsg,
                            stoppingToken);

                        if (ok)
                        {
                            config.LastGoldAlertDateVn = todayStr;
                            config.LastGoldSjcSellVnd = snap.SjcSell;
                            config.LastGoldRingSellVnd = snap.RingSell;
                            await _db.SaveConfigAsync(config, stoppingToken);
                            _logger.LogInformation("Đã gửi bản tin giá vàng sáng {Date} tới Admin {AdminId}", todayStr, config.AdminZaloChatId.Trim());
                        }
                        else
                        {
                            _logger.LogWarning("Gửi bản tin giá vàng sáng {Date} thất bại: {Err}", todayStr, err);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Lỗi trong vòng lặp kiểm tra báo cáo giá vàng hằng ngày.");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
