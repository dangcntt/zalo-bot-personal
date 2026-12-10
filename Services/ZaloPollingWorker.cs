namespace ZaloBotHSCB.Services;

public class ZaloPollingWorker : BackgroundService
{
    private readonly BotMongoContext _db;
    private readonly ZaloBotClient _zaloClient;
    private readonly ZaloMessageProcessorService _processor;
    private readonly ILogger<ZaloPollingWorker> _logger;

    public bool IsPollingActive { get; private set; }
    public string? LastPollingError { get; private set; }
    public DateTime? LastPollAtUtc { get; private set; }

    public ZaloPollingWorker(
        BotMongoContext db,
        ZaloBotClient zaloClient,
        ZaloMessageProcessorService processor,
        ILogger<ZaloPollingWorker> logger)
    {
        _db = db;
        _zaloClient = zaloClient;
        _processor = processor;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("ZaloPollingWorker đã khởi động.");

        // Warm up bot info (populates CachedBotName for stripping @mentions in groups)
        try
        {
            var initialCfg = await _db.GetOrSeedConfigAsync(stoppingToken);
            if (!string.IsNullOrWhiteSpace(initialCfg.BotToken))
            {
                var me = await _zaloClient.GetMeAsync(initialCfg.BotToken, stoppingToken);
                if (me.Ok)
                {
                    _logger.LogInformation("Kết nối Zalo Bot thành công: {BotName} (ID: {BotId})", me.BotName, me.BotId);
                }
                else
                {
                    _logger.LogWarning("Kiểm tra getMe chưa thành công: {Error}", me.ErrorMessage);
                }
            }
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Không thể kiểm tra getMe lúc khởi động.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var config = await _db.GetOrSeedConfigAsync(stoppingToken);
                if (!config.EnablePolling || string.IsNullOrWhiteSpace(config.BotToken))
                {
                    IsPollingActive = false;
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                IsPollingActive = true;
                var (ok, messages, error) = await _zaloClient.GetUpdatesAsync(config.BotToken, timeoutSeconds: 30, stoppingToken);
                LastPollAtUtc = DateTime.UtcNow;

                if (!ok)
                {
                    LastPollingError = error;
                    _logger.LogWarning("Zalo getUpdates gặp lỗi: {Error}", error);
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                LastPollingError = null;

                foreach (var msg in messages)
                {
                    try
                    {
                        await _processor.ProcessIncomingAsync(msg, stoppingToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Lỗi xử lý tin nhắn Zalo {MessageId}", msg.MessageId);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LastPollingError = ex.Message;
                _logger.LogError(ex, "Lỗi vòng lặp ZaloPollingWorker.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }

        IsPollingActive = false;
        _logger.LogInformation("ZaloPollingWorker đã dừng.");
    }
}
