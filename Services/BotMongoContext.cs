using MongoDB.Bson;
using MongoDB.Driver;
using ZaloBotHSCB.Models;

namespace ZaloBotHSCB.Services;

public class BotMongoContext
{
    private static readonly HashSet<string> BrokenGeminiModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "gemini-2.5-flash-lite",
        "gemini-2.5-pro",
        "gemini-4-argon",
        "gemini-4-hydrogen"
    };

    private readonly IMongoDatabase _database;
    private readonly IConfiguration _configuration;
    private readonly ILogger<BotMongoContext> _logger;

    public IMongoCollection<BotConfigModel> BotConfigs { get; }
    public IMongoCollection<KbDocumentModel> KbDocuments { get; }
    public IMongoCollection<KbChunkModel> KbChunks { get; }
    public IMongoCollection<ChatLogModel> ChatLogs { get; }
    public IMongoCollection<GroupAliasModel> GroupAliases { get; }
    public IMongoCollection<SupportTicketModel> SupportTickets { get; }
    public IMongoCollection<MonthlyQuotaModel> MonthlyQuotas { get; }
    public IMongoCollection<ReminderModel> Reminders { get; }
    public IMongoCollection<PersonalNoteModel> Notes { get; }
    public IMongoCollection<ChatSessionModel> ChatSessions { get; }
    public IMongoCollection<DevJobModel> DevJobs { get; }

    public BotMongoContext(IConfiguration configuration, ILogger<BotMongoContext> logger)
    {
        _configuration = configuration;
        _logger = logger;

        var connStr = configuration["MongoDbConfig:ConnectionString"] ?? "mongodb://localhost:27017";
        var dbName = configuration["MongoDbConfig:DatabaseName"] ?? "ZaloBotHSCBDb";

        var client = new MongoClient(connStr);
        _database = client.GetDatabase(dbName);

        BotConfigs = _database.GetCollection<BotConfigModel>("BOT_CONFIG");
        KbDocuments = _database.GetCollection<KbDocumentModel>("KB_DOCUMENTS");
        KbChunks = _database.GetCollection<KbChunkModel>("KB_CHUNKS");
        ChatLogs = _database.GetCollection<ChatLogModel>("ZALO_CHAT_LOGS");
        GroupAliases = _database.GetCollection<GroupAliasModel>("ZALO_GROUP_ALIASES");
        SupportTickets = _database.GetCollection<SupportTicketModel>("ZALO_SUPPORT_TICKETS");
        MonthlyQuotas = _database.GetCollection<MonthlyQuotaModel>("ZALO_MONTHLY_QUOTA");
        Reminders = _database.GetCollection<ReminderModel>("ZALO_REMINDERS");
        Notes = _database.GetCollection<PersonalNoteModel>("ZALO_NOTES");
        ChatSessions = _database.GetCollection<ChatSessionModel>("ZALO_CHAT_SESSIONS");
        DevJobs = _database.GetCollection<DevJobModel>("ZALO_DEV_JOBS");

        EnsureIndexes();
    }

    private void EnsureIndexes()
    {
        try
        {
            KbChunks.Indexes.CreateOne(
                new CreateIndexModel<KbChunkModel>(
                    Builders<KbChunkModel>.IndexKeys.Ascending(x => x.DocumentId)));

            EnsureChatLogsIndexes();

            SupportTickets.Indexes.CreateOne(
                new CreateIndexModel<SupportTicketModel>(
                    Builders<SupportTicketModel>.IndexKeys.Ascending(x => x.TicketCode)));

            SupportTickets.Indexes.CreateOne(
                new CreateIndexModel<SupportTicketModel>(
                    Builders<SupportTicketModel>.IndexKeys.Descending(x => x.CreatedAt)));

            Reminders.Indexes.CreateOne(
                new CreateIndexModel<ReminderModel>(
                    Builders<ReminderModel>.IndexKeys
                        .Ascending(x => x.Status)
                        .Ascending(x => x.RemindAtUtc)));

            Reminders.Indexes.CreateOne(
                new CreateIndexModel<ReminderModel>(
                    Builders<ReminderModel>.IndexKeys.Ascending(x => x.ReminderCode)));

            Notes.Indexes.CreateOne(
                new CreateIndexModel<PersonalNoteModel>(
                    Builders<PersonalNoteModel>.IndexKeys.Descending(x => x.CreatedAt)));

            Notes.Indexes.CreateOne(
                new CreateIndexModel<PersonalNoteModel>(
                    Builders<PersonalNoteModel>.IndexKeys.Ascending(x => x.NoteCode)));

            ChatSessions.Indexes.CreateOne(
                new CreateIndexModel<ChatSessionModel>(
                    Builders<ChatSessionModel>.IndexKeys.Descending(x => x.UpdatedAtUtc)));

            DevJobs.Indexes.CreateOne(
                new CreateIndexModel<DevJobModel>(
                    Builders<DevJobModel>.IndexKeys.Ascending(x => x.JobCode)));

            DevJobs.Indexes.CreateOne(
                new CreateIndexModel<DevJobModel>(
                    Builders<DevJobModel>.IndexKeys.Descending(x => x.UpdatedAtUtc)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể tạo index MongoDB (kiểm tra MongoDB đang chạy ở localhost:27017).");
        }
    }

    public async Task<BotConfigModel> GetOrSeedConfigAsync(CancellationToken ct = default)
    {
        var existing = await BotConfigs
            .Find(x => x.Id == BotConfigModel.DefaultId)
            .FirstOrDefaultAsync(ct);

        var envBotToken = _configuration["ZaloBot:BotToken"]?.Trim() ?? string.Empty;
        var envGeminiKey = _configuration["ZaloBot:GeminiApiKey"]?.Trim() ?? string.Empty;
        var envGeminiModel = _configuration["ZaloBot:GeminiModel"]?.Trim();
        var envOpenRouterKey = _configuration["ZaloBot:OpenRouterApiKey"]?.Trim() ?? string.Empty;
        var envOpenRouterModel = _configuration["ZaloBot:OpenRouterModel"]?.Trim();
        var envAiPrimaryProvider = _configuration["ZaloBot:AiPrimaryProvider"]?.Trim();
        var envEnableWebSearch = _configuration.GetValue<bool?>("ZaloBot:EnableWebSearch") ?? true;
        var envWebhookSecret = _configuration["ZaloBot:WebhookSecretToken"]?.Trim() ?? string.Empty;
        var envEnablePolling = _configuration.GetValue<bool?>("ZaloBot:EnablePolling") ?? true;
        var envPublicBaseUrl = _configuration["ZaloBot:PublicBaseUrl"]?.Trim() ?? string.Empty;
        var envAdminChatId = _configuration["ZaloBot:AdminZaloChatId"]?.Trim() ?? string.Empty;
        var rawBotMode = _configuration["ZaloBot:BotMode"]?.Trim();
        var envBotMode = string.Equals(rawBotMode, BotConfigModel.ModePersonal, StringComparison.OrdinalIgnoreCase)
            ? BotConfigModel.ModePersonal
            : BotConfigModel.ModeHscbcc;
        var envAllowedChatIds = _configuration["ZaloBot:AllowedChatIds"]?.Trim() ?? string.Empty;
        var envAutoQuotaSaver = _configuration.GetValue<bool?>("ZaloBot:AutoQuotaSaver") ?? true;
        var envGitHubToken = _configuration["ZaloBot:GitHubToken"]?.Trim() ?? string.Empty;
        var envGitHubRepo = _configuration["ZaloBot:GitHubRepo"]?.Trim();
        var envThatimApiKey = _configuration["ZaloBot:ThatimApiKey"]?.Trim()
            ?? Environment.GetEnvironmentVariable("THATIM_API_KEY")?.Trim()
            ?? string.Empty;
        var envEnableSendPhotos = _configuration.GetValue<bool?>("ZaloBot:EnableSendPhotos");
        var envEnableAdminEscalation = _configuration.GetValue<bool?>("ZaloBot:EnableAdminEscalation");

        if (existing is not null)
        {
            // Sync initial token/key from appsettings.Development.json or Cloud env vars if DB field is still empty
            var changed = false;
            if (string.IsNullOrWhiteSpace(existing.BotToken) && !string.IsNullOrWhiteSpace(envBotToken))
            {
                existing.BotToken = envBotToken;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.GeminiApiKey) && !string.IsNullOrWhiteSpace(envGeminiKey))
            {
                existing.GeminiApiKey = envGeminiKey;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.GeminiModel) || BrokenGeminiModels.Contains(existing.GeminiModel.Trim()))
            {
                existing.GeminiModel = string.IsNullOrWhiteSpace(envGeminiModel) ? BotConfigModel.DefaultGeminiModel : envGeminiModel;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.OpenRouterApiKey) && !string.IsNullOrWhiteSpace(envOpenRouterKey))
            {
                existing.OpenRouterApiKey = envOpenRouterKey;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.OpenRouterModel))
            {
                existing.OpenRouterModel = string.IsNullOrWhiteSpace(envOpenRouterModel) ? "openrouter/free" : envOpenRouterModel;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.AiPrimaryProvider))
            {
                existing.AiPrimaryProvider = string.Equals(envAiPrimaryProvider, BotConfigModel.ProviderOpenRouter, StringComparison.OrdinalIgnoreCase)
                    ? BotConfigModel.ProviderOpenRouter
                    : BotConfigModel.ProviderGemini;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.PublicBaseUrl) && !string.IsNullOrWhiteSpace(envPublicBaseUrl))
            {
                existing.PublicBaseUrl = envPublicBaseUrl;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.AdminZaloChatId) && !string.IsNullOrWhiteSpace(envAdminChatId))
            {
                existing.AdminZaloChatId = envAdminChatId;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.WebhookSecretToken) && !string.IsNullOrWhiteSpace(envWebhookSecret))
            {
                existing.WebhookSecretToken = envWebhookSecret;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.AllowedChatIds) && !string.IsNullOrWhiteSpace(envAllowedChatIds))
            {
                existing.AllowedChatIds = envAllowedChatIds;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.BotMode))
            {
                existing.BotMode = envBotMode;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.GitHubToken) && !string.IsNullOrWhiteSpace(envGitHubToken))
            {
                existing.GitHubToken = envGitHubToken;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.GitHubRepo))
            {
                existing.GitHubRepo = string.IsNullOrWhiteSpace(envGitHubRepo) ? "dangcntt/zalo-bot-personal" : envGitHubRepo;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.ThatimApiKey) && !string.IsNullOrWhiteSpace(envThatimApiKey))
            {
                existing.ThatimApiKey = envThatimApiKey;
                changed = true;
            }

            if (changed)
            {
                existing.UpdatedAt = DateTime.UtcNow;
                await BotConfigs.ReplaceOneAsync(x => x.Id == existing.Id, existing, cancellationToken: ct);
            }

            return existing;
        }

        var isPersonal = string.Equals(envBotMode, BotConfigModel.ModePersonal, StringComparison.OrdinalIgnoreCase);
        var seeded = new BotConfigModel
        {
            Id = BotConfigModel.DefaultId,
            BotMode = envBotMode,
            AllowedChatIds = envAllowedChatIds,
            AutoQuotaSaver = envAutoQuotaSaver,
            BotToken = envBotToken,
            GeminiApiKey = envGeminiKey,
            GeminiModel = string.IsNullOrWhiteSpace(envGeminiModel) ? BotConfigModel.DefaultGeminiModel : envGeminiModel,
            OpenRouterApiKey = envOpenRouterKey,
            OpenRouterModel = string.IsNullOrWhiteSpace(envOpenRouterModel) ? "openrouter/free" : envOpenRouterModel,
            AiPrimaryProvider = string.Equals(envAiPrimaryProvider, BotConfigModel.ProviderOpenRouter, StringComparison.OrdinalIgnoreCase)
                ? BotConfigModel.ProviderOpenRouter
                : BotConfigModel.ProviderGemini,
            EnableWebSearch = envEnableWebSearch,
            EnablePolling = envEnablePolling,
            WebhookSecretToken = envWebhookSecret,
            PublicBaseUrl = envPublicBaseUrl,
            AdminZaloChatId = envAdminChatId,
            SystemPrompt = isPersonal ? BotConfigModel.PersonalDefaultSystemPrompt : BotConfigModel.DefaultSystemPrompt,
            WelcomeMessage = isPersonal ? BotConfigModel.PersonalDefaultWelcomeMessage : BotConfigModel.DefaultWelcomeMessage,
            FallbackMessage = isPersonal
                ? "Xin lỗi, hiện chưa nhận được phản hồi từ AI. Vui lòng thử lại sau."
                : BotConfigModel.DefaultFallbackMessage,
            EnableSendPhotos = envEnableSendPhotos ?? !isPersonal,
            EnableAdminEscalation = envEnableAdminEscalation ?? !isPersonal,
            GitHubToken = envGitHubToken,
            GitHubRepo = string.IsNullOrWhiteSpace(envGitHubRepo) ? "dangcntt/zalo-bot-personal" : envGitHubRepo,
            ThatimApiKey = envThatimApiKey,
            UpdatedAt = DateTime.UtcNow
        };

        await BotConfigs.ReplaceOneAsync(
            x => x.Id == seeded.Id,
            seeded,
            new ReplaceOptions { IsUpsert = true },
            ct);

        return seeded;
    }

    public async Task SaveConfigAsync(BotConfigModel config, CancellationToken ct = default)
    {
        config.Id = BotConfigModel.DefaultId;
        config.UpdatedAt = DateTime.UtcNow;
        await BotConfigs.ReplaceOneAsync(
            x => x.Id == config.Id,
            config,
            new ReplaceOptions { IsUpsert = true },
            ct);
    }

    public async Task<string> GetGroupNameAsync(string groupId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(groupId))
            return string.Empty;

        var alias = await GroupAliases
            .Find(x => x.GroupId == groupId.Trim())
            .FirstOrDefaultAsync(ct);

        return alias?.GroupName?.Trim() ?? string.Empty;
    }

    public async Task EnsureGroupTrackedAsync(string groupId, string? detectedTitle = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(groupId))
            return;

        var trimmedId = groupId.Trim();
        var cleanTitle = detectedTitle?.Trim() ?? string.Empty;
        var existing = await GroupAliases.Find(x => x.GroupId == trimmedId).FirstOrDefaultAsync(ct);
        if (existing is null)
        {
            await GroupAliases.ReplaceOneAsync(
                x => x.GroupId == trimmedId,
                new GroupAliasModel
                {
                    GroupId = trimmedId,
                    GroupName = cleanTitle,
                    UpdatedAt = DateTime.UtcNow
                },
                new ReplaceOptions { IsUpsert = true },
                ct);
        }
        else if (string.IsNullOrWhiteSpace(existing.GroupName) && !string.IsNullOrWhiteSpace(cleanTitle))
        {
            existing.GroupName = cleanTitle;
            existing.UpdatedAt = DateTime.UtcNow;
            await GroupAliases.ReplaceOneAsync(x => x.GroupId == trimmedId, existing, cancellationToken: ct);
        }
    }

    public async Task UpsertGroupAliasAsync(string groupId, string groupName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(groupId))
            return;

        var trimmedId = groupId.Trim();
        await GroupAliases.ReplaceOneAsync(
            x => x.GroupId == trimmedId,
            new GroupAliasModel
            {
                GroupId = trimmedId,
                GroupName = groupName?.Trim() ?? string.Empty,
                UpdatedAt = DateTime.UtcNow
            },
            new ReplaceOptions { IsUpsert = true },
            ct);
    }

    public static string GetCurrentVnMonthKey() => DateTime.UtcNow.AddHours(7).ToString("yyyy-MM");

    public async Task<MonthlyQuotaModel> GetOrInitMonthlyQuotaAsync(CancellationToken ct = default)
    {
        var monthKey = GetCurrentVnMonthKey();
        var existing = await MonthlyQuotas
            .Find(x => x.MonthKey == monthKey)
            .FirstOrDefaultAsync(ct);

        if (existing is not null)
            return existing;

        var vnNow = DateTime.UtcNow.AddHours(7);
        var utcMonthStart = DateTime.SpecifyKind(
            new DateTime(vnNow.Year, vnNow.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).AddHours(-7),
            DateTimeKind.Utc);

        var logs = await ChatLogs
            .Find(x => x.CreatedAt >= utcMonthStart)
            .ToListAsync(ct);

        var photosSent = logs.Sum(l => l.SentImages.Count);
        var messagesSent = logs.Count + photosSent + logs.Count(l => l.EscalatedToAdmin);
        var userIds = logs
            .Where(l => !string.IsNullOrWhiteSpace(l.SenderId))
            .Select(l => l.SenderId.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var groupIds = logs
            .Where(l => l.ChatType.Equals("GROUP", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(l.ChatId))
            .Select(l => l.ChatId.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var insertUpdate = Builders<MonthlyQuotaModel>.Update
            .SetOnInsert(x => x.MonthKey, monthKey)
            .SetOnInsert(x => x.MessagesSent, messagesSent)
            .SetOnInsert(x => x.PhotosSent, photosSent)
            .SetOnInsert(x => x.UniqueUserIds, userIds)
            .SetOnInsert(x => x.UniqueGroupIds, groupIds)
            .SetOnInsert(x => x.Warned80, false)
            .SetOnInsert(x => x.Warned95, false)
            .SetOnInsert(x => x.UpdatedAt, DateTime.UtcNow);

        await MonthlyQuotas.UpdateOneAsync(
            x => x.MonthKey == monthKey,
            insertUpdate,
            new UpdateOptions { IsUpsert = true },
            ct);

        return await MonthlyQuotas.Find(x => x.MonthKey == monthKey).FirstOrDefaultAsync(ct)
               ?? new MonthlyQuotaModel
               {
                   MonthKey = monthKey,
                   MessagesSent = messagesSent,
                   PhotosSent = photosSent,
                   UniqueUserIds = userIds,
                   UniqueGroupIds = groupIds
               };
    }

    public async Task RecordOutboundSendAsync(int messageParts = 1, int photos = 0, CancellationToken ct = default)
    {
        if (messageParts <= 0 && photos <= 0)
            return;

        var quota = await GetOrInitMonthlyQuotaAsync(ct);
        var update = Builders<MonthlyQuotaModel>.Update
            .Inc(x => x.MessagesSent, messageParts + photos)
            .Inc(x => x.PhotosSent, photos)
            .Set(x => x.UpdatedAt, DateTime.UtcNow);

        await MonthlyQuotas.UpdateOneAsync(x => x.MonthKey == quota.MonthKey, update, cancellationToken: ct);
    }

    public async Task RecordInboundParticipantAsync(string? senderId, string? groupId, CancellationToken ct = default)
    {
        var cleanSender = senderId?.Trim();
        var cleanGroup = groupId?.Trim();
        if (string.IsNullOrEmpty(cleanSender) && string.IsNullOrEmpty(cleanGroup))
            return;

        var quota = await GetOrInitMonthlyQuotaAsync(ct);
        var updates = new List<UpdateDefinition<MonthlyQuotaModel>>
        {
            Builders<MonthlyQuotaModel>.Update.Set(x => x.UpdatedAt, DateTime.UtcNow)
        };

        if (!string.IsNullOrEmpty(cleanSender))
            updates.Add(Builders<MonthlyQuotaModel>.Update.AddToSet(x => x.UniqueUserIds, cleanSender));

        if (!string.IsNullOrEmpty(cleanGroup))
            updates.Add(Builders<MonthlyQuotaModel>.Update.AddToSet(x => x.UniqueGroupIds, cleanGroup));

        await MonthlyQuotas.UpdateOneAsync(
            x => x.MonthKey == quota.MonthKey,
            Builders<MonthlyQuotaModel>.Update.Combine(updates),
            cancellationToken: ct);
    }

    public async Task<int?> ClaimQuotaWarningThresholdAsync(CancellationToken ct = default)
    {
        var quota = await GetOrInitMonthlyQuotaAsync(ct);
        var threshold95 = (int)(MonthlyQuotaModel.BasicMessageLimit * 0.95);
        var threshold80 = (int)(MonthlyQuotaModel.BasicMessageLimit * 0.80);

        if (quota.MessagesSent >= threshold95 && !quota.Warned95)
        {
            var claimed = await MonthlyQuotas.FindOneAndUpdateAsync<MonthlyQuotaModel>(
                x => x.MonthKey == quota.MonthKey && !x.Warned95,
                Builders<MonthlyQuotaModel>.Update
                    .Set(x => x.Warned95, true)
                    .Set(x => x.Warned80, true)
                    .Set(x => x.UpdatedAt, DateTime.UtcNow),
                cancellationToken: ct);
            if (claimed is not null)
                return 95;
        }
        else if (quota.MessagesSent >= threshold80 && !quota.Warned80)
        {
            var claimed = await MonthlyQuotas.FindOneAndUpdateAsync<MonthlyQuotaModel>(
                x => x.MonthKey == quota.MonthKey && !x.Warned80,
                Builders<MonthlyQuotaModel>.Update
                    .Set(x => x.Warned80, true)
                    .Set(x => x.UpdatedAt, DateTime.UtcNow),
                cancellationToken: ct);
            if (claimed is not null)
                return 80;
        }

        return null;
    }

    public async Task<string> GenerateNextTicketCodeAsync(CancellationToken ct = default)
    {
        var count = await SupportTickets.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var nextNum = count + 101;
        while (await SupportTickets.Find(x => x.TicketCode == $"T{nextNum}").AnyAsync(ct))
        {
            nextNum++;
        }
        return $"T{nextNum}";
    }

    private void EnsureChatLogsIndexes()
    {
        ChatLogs.Indexes.CreateOne(
            new CreateIndexModel<ChatLogModel>(
                Builders<ChatLogModel>.IndexKeys.Descending(x => x.CreatedAt)));

        ChatLogs.Indexes.CreateOne(
            new CreateIndexModel<ChatLogModel>(
                Builders<ChatLogModel>.IndexKeys.Ascending(x => x.MessageId)));
    }

    public async Task<DbStatsDto> GetDatabaseStatsAsync(CancellationToken ct = default)
    {
        var dbStatsDoc = await _database.RunCommandAsync<BsonDocument>(
            new BsonDocument("dbStats", 1),
            cancellationToken: ct);

        var dataSize = ReadBsonLong(dbStatsDoc, "dataSize");
        var storageSize = ReadBsonLong(dbStatsDoc, "storageSize");
        var indexSize = ReadBsonLong(dbStatsDoc, "indexSize");
        var totalDocs = ReadBsonLong(dbStatsDoc, "objects");

        var existingNames = await (await _database.ListCollectionNamesAsync(cancellationToken: ct)).ToListAsync(ct);
        var existingSet = new HashSet<string>(existingNames, StringComparer.Ordinal);

        string[] knownCollections =
        [
            "ZALO_CHAT_LOGS",
            "ZALO_CHAT_SESSIONS",
            "ZALO_DEV_JOBS",
            "ZALO_REMINDERS",
            "ZALO_NOTES",
            "BOT_CONFIG",
            "KB_DOCUMENTS",
            "KB_CHUNKS",
            "ZALO_GROUP_ALIASES",
            "ZALO_SUPPORT_TICKETS",
            "ZALO_MONTHLY_QUOTA"
        ];

        var allNames = existingNames
            .Union(knownCollections, StringComparer.Ordinal)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var collections = new List<DbCollectionStatDto>();
        foreach (var colName in allNames)
        {
            long count = 0;
            long colData = 0;
            long colStorage = 0;
            long colIndex = 0;

            if (existingSet.Contains(colName))
            {
                try
                {
                    var colStatsDoc = await _database.RunCommandAsync<BsonDocument>(
                        new BsonDocument("collStats", colName),
                        cancellationToken: ct);

                    count = ReadBsonLong(colStatsDoc, "count");
                    colData = ReadBsonLong(colStatsDoc, "size");
                    colStorage = ReadBsonLong(colStatsDoc, "storageSize");
                    colIndex = ReadBsonLong(colStatsDoc, "totalIndexSize");
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Không lấy được collStats cho {Collection}, chuyển sang đếm bản ghi.", colName);
                    try
                    {
                        count = await _database.GetCollection<BsonDocument>(colName)
                            .CountDocumentsAsync(_ => true, cancellationToken: ct);
                    }
                    catch
                    {
                        count = 0;
                    }
                }
            }

            collections.Add(new DbCollectionStatDto
            {
                Name = colName,
                Label = GetCollectionLabel(colName),
                DocumentCount = count,
                DataSizeBytes = colData,
                StorageSizeBytes = colStorage,
                IndexSizeBytes = colIndex
            });
        }

        collections = collections
            .OrderByDescending(c => c.TotalUsedBytes)
            .ThenByDescending(c => c.DocumentCount)
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .ToList();

        var colSumStorage = collections.Sum(c => c.StorageSizeBytes);
        var colSumIndex = collections.Sum(c => c.IndexSizeBytes);
        var colSumData = collections.Sum(c => c.DataSizeBytes);
        var colSumDocs = collections.Sum(c => c.DocumentCount);

        if (storageSize == 0 && colSumStorage > 0)
            storageSize = colSumStorage;
        if (indexSize == 0 && colSumIndex > 0)
            indexSize = colSumIndex;
        if (dataSize == 0 && colSumData > 0)
            dataSize = colSumData;
        if (totalDocs == 0 && colSumDocs > 0)
            totalDocs = colSumDocs;

        var totalUsed = storageSize + indexSize;
        if (totalUsed == 0 && dataSize > 0)
            totalUsed = dataSize;

        var percentUsed = Math.Round(totalUsed * 100.0 / DbStatsDto.FreeM0LimitBytes, 2);
        var statusLevel = percentUsed >= 85 ? "danger" : (percentUsed >= 65 ? "warning" : "ok");

        return new DbStatsDto
        {
            DatabaseName = _database.DatabaseNamespace.DatabaseName,
            DataSizeBytes = dataSize,
            StorageSizeBytes = storageSize,
            IndexSizeBytes = indexSize,
            TotalUsedBytes = totalUsed,
            QuotaLimitBytes = DbStatsDto.FreeM0LimitBytes,
            PercentUsed = percentUsed,
            StatusLevel = statusLevel,
            TotalDocuments = totalDocs,
            Collections = collections,
            CheckedAtUtc = DateTime.UtcNow
        };
    }

    public async Task<long> ClearChatLogsAndReclaimAsync(CancellationToken ct = default)
    {
        var count = await ChatLogs.CountDocumentsAsync(_ => true, cancellationToken: ct);
        try
        {
            await _database.DropCollectionAsync("ZALO_CHAT_LOGS", ct);
            EnsureChatLogsIndexes();
            return count;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Drop collection ZALO_CHAT_LOGS không khả dụng, fallback sang DeleteManyAsync.");
            var del = await ChatLogs.DeleteManyAsync(_ => true, ct);
            return del.DeletedCount > 0 ? del.DeletedCount : count;
        }
    }

    public async Task<string> GenerateNextReminderCodeAsync(CancellationToken ct = default)
    {
        var count = await Reminders.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var nextNum = count + 101;
        while (await Reminders.Find(x => x.ReminderCode == $"R{nextNum}").AnyAsync(ct))
        {
            nextNum++;
        }
        return $"R{nextNum}";
    }

    public async Task<List<ReminderModel>> ClaimDueRemindersAsync(CancellationToken ct = default)
    {
        var claimed = new List<ReminderModel>();
        var now = DateTime.UtcNow;

        for (var i = 0; i < 20; i++)
        {
            var filter = Builders<ReminderModel>.Filter.Eq(x => x.Status, "Pending") &
                         Builders<ReminderModel>.Filter.Lte(x => x.RemindAtUtc, now);
            var update = Builders<ReminderModel>.Update
                .Set(x => x.Status, "Sent")
                .Set(x => x.SentAt, now);

            var doc = await Reminders.FindOneAndUpdateAsync<ReminderModel>(
                filter,
                update,
                new FindOneAndUpdateOptions<ReminderModel>
                {
                    Sort = Builders<ReminderModel>.Sort.Ascending(x => x.RemindAtUtc),
                    ReturnDocument = ReturnDocument.After
                },
                ct);

            if (doc is null)
                break;

            if (string.Equals(doc.RepeatRule, "Weekly", StringComparison.OrdinalIgnoreCase))
            {
                var firedAtUtc = doc.RemindAtUtc;
                var nextUtc = firedAtUtc;
                while (nextUtc <= now)
                    nextUtc = nextUtc.AddDays(7);

                var rescheduleUpdate = Builders<ReminderModel>.Update
                    .Set(x => x.Status, "Pending")
                    .Set(x => x.RemindAtUtc, nextUtc)
                    .Set(x => x.SentAt, now);

                await Reminders.UpdateOneAsync(
                    Builders<ReminderModel>.Filter.Eq(x => x.Id, doc.Id),
                    rescheduleUpdate,
                    cancellationToken: ct);

                doc.RemindAtUtc = firedAtUtc;
            }

            claimed.Add(doc);
        }

        return claimed;
    }

    public async Task<string> GenerateNextNoteCodeAsync(CancellationToken ct = default)
    {
        var count = await Notes.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var nextNum = count + 101;
        while (await Notes.Find(x => x.NoteCode == $"N{nextNum}").AnyAsync(ct))
        {
            nextNum++;
        }
        return $"N{nextNum}";
    }

    public async Task<List<PersonalNoteModel>> SearchNotesAsync(
        string? senderId,
        string? chatId,
        string? query,
        int limit = 10,
        CancellationToken ct = default)
    {
        FilterDefinition<PersonalNoteModel> scopeFilter = Builders<PersonalNoteModel>.Filter.Empty;
        var cleanSender = senderId?.Trim();
        var cleanChat = chatId?.Trim();
        if (!string.IsNullOrEmpty(cleanSender) && !string.IsNullOrEmpty(cleanChat))
        {
            scopeFilter = Builders<PersonalNoteModel>.Filter.Eq(x => x.SenderId, cleanSender) |
                          Builders<PersonalNoteModel>.Filter.Eq(x => x.ChatId, cleanChat);
        }
        else if (!string.IsNullOrEmpty(cleanSender))
        {
            scopeFilter = Builders<PersonalNoteModel>.Filter.Eq(x => x.SenderId, cleanSender);
        }
        else if (!string.IsNullOrEmpty(cleanChat))
        {
            scopeFilter = Builders<PersonalNoteModel>.Filter.Eq(x => x.ChatId, cleanChat);
        }

        var candidates = await Notes
            .Find(scopeFilter)
            .SortByDescending(x => x.CreatedAt)
            .Limit(150)
            .ToListAsync(ct);

        var normQuery = DocumentParserService.NormalizeForSearch(query ?? string.Empty);
        if (string.IsNullOrWhiteSpace(normQuery))
            return candidates.Take(limit).ToList();

        var tokens = normQuery
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (tokens.Count == 0)
            return candidates.Take(limit).ToList();

        var scored = new List<(PersonalNoteModel Note, int Score)>();
        foreach (var note in candidates)
        {
            var hay = string.IsNullOrWhiteSpace(note.NormalizedSearch)
                ? DocumentParserService.NormalizeForSearch($"{note.Title} {note.Content}")
                : note.NormalizedSearch;

            var score = 0;
            if (hay.Contains(normQuery, StringComparison.Ordinal))
                score += 5;

            foreach (var tok in tokens)
            {
                if (hay.Contains(tok, StringComparison.Ordinal))
                    score += 2;
            }

            if (score > 0)
                scored.Add((note, score));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Note.CreatedAt)
            .Take(limit)
            .Select(x => x.Note)
            .ToList();
    }

    private static string GetCollectionLabel(string name) => name switch
    {
        "ZALO_CHAT_LOGS" => "Nhật ký tin nhắn Zalo",
        "ZALO_CHAT_SESSIONS" => "Phiên nhớ ngữ cảnh từng người",
        "ZALO_DEV_JOBS" => "Kho đề xuất & AI Dev Jobs",
        "ZALO_REMINDERS" => "Lịch nhắc việc (/nhac)",
        "ZALO_NOTES" => "Ghi chú cá nhân (/luu)",
        "BOT_CONFIG" => "Cấu hình Bot & API Key",
        "KB_DOCUMENTS" => "Tài liệu HDSD / Ghi chú",
        "KB_CHUNKS" => "Đoạn kiến thức đã tách",
        "ZALO_GROUP_ALIASES" => "Danh sách nhóm Zalo",
        "ZALO_SUPPORT_TICKETS" => "Phiếu hỗ trợ kỹ thuật",
        "ZALO_MONTHLY_QUOTA" => "Thống kê hạn mức tháng",
        _ => "Collection khác"
    };

    public async Task<ChatSessionModel?> GetChatSessionAsync(string sessionKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionKey))
            return null;

        return await ChatSessions.Find(x => x.Id == sessionKey.Trim()).FirstOrDefaultAsync(ct);
    }

    public async Task SaveChatSessionAsync(ChatSessionModel session, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(session.Id))
            return;

        await ChatSessions.ReplaceOneAsync(
            x => x.Id == session.Id,
            session,
            new ReplaceOptions { IsUpsert = true },
            ct);
    }

    public async Task DeleteChatSessionAsync(string sessionKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionKey))
            return;

        await ChatSessions.DeleteOneAsync(x => x.Id == sessionKey.Trim(), ct);
    }

    public async Task<long> ClearAllChatSessionsAsync(CancellationToken ct = default)
    {
        var del = await ChatSessions.DeleteManyAsync(_ => true, ct);
        return del.DeletedCount;
    }

    public async Task<long> PruneExpiredChatSessionsAsync(TimeSpan maxAge, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow - maxAge;
        var del = await ChatSessions.DeleteManyAsync(x => x.UpdatedAtUtc < cutoff, ct);
        return del.DeletedCount;
    }

    public async Task<string> GenerateNextDevJobCodeAsync(CancellationToken ct = default)
    {
        var count = await DevJobs.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var nextNum = count + 101;
        while (await DevJobs.Find(x => x.JobCode == $"D{nextNum}").AnyAsync(ct))
        {
            nextNum++;
        }
        return $"D{nextNum}";
    }

    public async Task<long> CountRecentProposalsBySenderAsync(
        string senderId,
        TimeSpan window,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(senderId))
            return 0;

        var cutoff = DateTime.UtcNow - window;
        var filter = Builders<DevJobModel>.Filter.Eq(x => x.ProposerId, senderId.Trim()) &
                     Builders<DevJobModel>.Filter.Eq(x => x.Source, DevJobModel.SourceProposal) &
                     Builders<DevJobModel>.Filter.Gte(x => x.CreatedAtUtc, cutoff);
        return await DevJobs.CountDocumentsAsync(filter, cancellationToken: ct);
    }

    public async Task<DevJobModel?> FindDevJobByCodeAsync(string? rawCode, CancellationToken ct = default)
    {
        var clean = (rawCode ?? string.Empty).Trim().TrimStart('#').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(clean))
            return null;

        if (!clean.StartsWith('D') && clean.All(char.IsDigit))
            clean = "D" + clean;

        return await DevJobs.Find(x => x.JobCode == clean).FirstOrDefaultAsync(ct);
    }

    private static long ReadBsonLong(BsonDocument doc, string key)
    {
        if (!doc.TryGetValue(key, out var val) || val.IsBsonNull)
            return 0;

        return val.BsonType switch
        {
            BsonType.Int32 => val.AsInt32,
            BsonType.Int64 => val.AsInt64,
            BsonType.Double => (long)Math.Round(val.AsDouble),
            BsonType.Decimal128 => (long)Decimal128.ToDecimal(val.AsDecimal128),
            _ => 0
        };
    }
}
