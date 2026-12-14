namespace ZaloBotHSCB.Services;

public class ReminderWorker : BackgroundService
{
    private readonly BotMongoContext _db;
    private readonly ZaloBotClient _zaloClient;
    private readonly ILogger<ReminderWorker> _logger;

    public ReminderWorker(
        BotMongoContext db,
        ZaloBotClient zaloClient,
        ILogger<ReminderWorker> logger)
    {
        _db = db;
        _zaloClient = zaloClient;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var dueList = await _db.ClaimDueRemindersAsync(stoppingToken);
                if (dueList.Count > 0)
                {
                    var config = await _db.GetOrSeedConfigAsync(stoppingToken);
                    if (!string.IsNullOrWhiteSpace(config.BotToken))
                    {
                        foreach (var reminder in dueList)
                        {
                            var vnTime = reminder.RemindAtUtc.AddHours(7);
                            var isWeekly = string.Equals(reminder.RepeatRule, "Weekly", StringComparison.OrdinalIgnoreCase);
                            var repeatLine = string.Empty;
                            if (isWeekly)
                            {
                                var nowVn = DateTime.UtcNow.AddHours(7);
                                var nextVn = vnTime.AddDays(7);
                                while (nextVn <= nowVn)
                                    nextVn = nextVn.AddDays(7);
                                repeatLine = $"\n🔁 Lặp lại hằng tuần (lần tới: {nextVn:HH:mm dd/MM/yyyy})";
                            }

                            var msg =
                                $"""
                                ⏰ NHẮC VIỆC (#{reminder.ReminderCode})
                                📌 {reminder.Content}
                                🕒 Đúng hẹn lúc {vnTime:HH:mm dd/MM/yyyy}{repeatLine}
                                """.Replace("\r\n", "\n");

                            var isGroup = string.Equals(reminder.ChatType, "GROUP", StringComparison.OrdinalIgnoreCase);
                            var (ok, err) = isGroup && config.IsPersonalMode
                                ? await _zaloClient.SendGroupReplyAsync(config.BotToken, reminder.ChatId, reminder.SenderName, quotedPreview: null, msg, stoppingToken)
                                : await _zaloClient.SendMessageAsync(config.BotToken, reminder.ChatId, msg, stoppingToken);

                            if (!ok)
                            {
                                _logger.LogWarning("Gửi nhắc việc #{Code} tới {ChatId} thất bại: {Err}", reminder.ReminderCode, reminder.ChatId, err);
                            }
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
                _logger.LogWarning(ex, "Lỗi trong vòng lặp kiểm tra lịch nhắc việc.");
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
