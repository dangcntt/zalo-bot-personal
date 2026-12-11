using System.IO.Compression;
using System.Security.Cryptography;
using MongoDB.Driver;
using ZaloBotHSCB.Models;

namespace ZaloBotHSCB.Services;

public class KnowledgeBaseService
{
    private readonly BotMongoContext _db;
    private readonly DocumentParserService _parser;
    private readonly IConfiguration _configuration;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<KnowledgeBaseService> _logger;

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "la", "cua", "va", "cho", "voi", "thi", "bi", "sao", "nhu", "the", "nao",
        "oi", "bot", "anh", "chi", "em", "toi", "minh", "giup", "hoi", "ve", "trong",
        "phan", "mem", "duoc", "khong", "ko", "k", "co", "can", "lam", "de", "nhung",
        "cac", "mot", "nay", "kia", "do", "day", "khi", "ma", "tu", "den", "vao", "ra",
        "tren", "duoi", "da", "dang", "se", "hay", "hoac", "xin", "vui", "long", "nho",
        "a", "ah", "ak", "nhe", "nha", "di", "voi", "gi", "bao", "nhieu"
    };

    public KnowledgeBaseService(
        BotMongoContext db,
        DocumentParserService parser,
        IConfiguration configuration,
        IWebHostEnvironment env,
        ILogger<KnowledgeBaseService> logger)
    {
        _db = db;
        _parser = parser;
        _configuration = configuration;
        _env = env;
        _logger = logger;
    }

    public string GetDocsFolderPath()
    {
        var configured = _configuration["ZaloBot:DocsFolder"] ?? "TaiLieuHDSD";
        var fullPath = Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(_env.ContentRootPath, configured);

        Directory.CreateDirectory(fullPath);
        return fullPath;
    }

    public async Task<KbDocumentModel> IngestFileAsync(
        string fileName,
        Stream contentStream,
        long fileSize,
        string source = "Upload",
        CancellationToken ct = default)
    {
        var safeFileName = Path.GetFileName(fileName);
        var ext = Path.GetExtension(safeFileName).ToLowerInvariant();
        if (!DocumentParserService.SupportedExtensions.Contains(ext))
        {
            throw new NotSupportedException($"Chỉ hỗ trợ các file: {string.Join(", ", DocumentParserService.SupportedExtensions)}");
        }

        using var ms = new MemoryStream();
        await contentStream.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        var contentHash = ComputeVersionedHash(bytes);

        ms.Position = 0;
        var parsedChunks = _parser.ParseToChunks(safeFileName, ms);
        if (parsedChunks.Count == 0)
        {
            throw new InvalidOperationException($"Không đọc được nội dung văn bản nào từ file '{safeFileName}'.");
        }

        // Replace existing document with the same filename so updates stay clean without duplicates
        var existingDocs = await _db.KbDocuments
            .Find(x => x.FileName == safeFileName)
            .ToListAsync(ct);

        foreach (var oldDoc in existingDocs)
        {
            await _db.KbChunks.DeleteManyAsync(x => x.DocumentId == oldDoc.Id, ct);
            await _db.KbDocuments.DeleteOneAsync(x => x.Id == oldDoc.Id, ct);
        }

        var docModel = new KbDocumentModel
        {
            FileName = safeFileName,
            FileType = ext,
            FileSize = fileSize > 0 ? fileSize : bytes.Length,
            ChunkCount = parsedChunks.Count,
            Source = source,
            ContentHash = contentHash,
            UploadedAt = DateTime.UtcNow
        };

        await _db.KbDocuments.InsertOneAsync(docModel, cancellationToken: ct);

        var chunkModels = parsedChunks.Select((c, idx) =>
        {
            var normalized = DocumentParserService.NormalizeForSearch($"{c.SectionTitle} {c.Content}");
            var enriched = DocumentParserService.ExpandWithSynonyms(normalized);

            return new KbChunkModel
            {
                DocumentId = docModel.Id,
                DocumentName = docModel.FileName,
                SectionTitle = c.SectionTitle,
                Content = c.Content,
                NormalizedSearchText = enriched,
                ChunkIndex = idx,
                Images = c.Images,
                CreatedAt = DateTime.UtcNow
            };
        }).ToList();

        if (chunkModels.Count > 0)
        {
            await _db.KbChunks.InsertManyAsync(chunkModels, cancellationToken: ct);
        }

        _logger.LogInformation("Đã nạp tài liệu HDSD '{FileName}' ({Chunks} đoạn kiến thức).", docModel.FileName, docModel.ChunkCount);
        return docModel;
    }

    public async Task<(int Imported, int Skipped, List<string> Errors)> ScanDocsFolderAsync(CancellationToken ct = default)
    {
        var folder = GetDocsFolderPath();
        var imported = 0;
        var skipped = 0;
        var errors = new List<string>();

        var files = Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
            .Where(f => DocumentParserService.SupportedExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(f => f)
            .ToList();

        var existingByFile = (await _db.KbDocuments.Find(_ => true).ToListAsync(ct))
            .GroupBy(x => x.FileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var filePath in files)
        {
            var fileName = Path.GetFileName(filePath);
            try
            {
                var bytes = await File.ReadAllBytesAsync(filePath, ct);
                var hash = ComputeVersionedHash(bytes);

                if (existingByFile.TryGetValue(fileName, out var existing) &&
                    string.Equals(existing.ContentHash, hash, StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    continue;
                }

                using var ms = new MemoryStream(bytes);
                await IngestFileAsync(fileName, ms, bytes.Length, source: "Folder", ct);
                imported++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Lỗi đọc file '{FileName}' trong thư mục TaiLieuHDSD.", fileName);
                errors.Add($"{fileName}: {ex.Message}");
            }
        }

        return (imported, skipped, errors);
    }

    public async Task AppendLearnedQaAsync(string question, string answer, CancellationToken ct = default)
    {
        var cleanQ = (question ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        var cleanA = (answer ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanQ) || string.IsNullOrWhiteSpace(cleanA))
            return;

        if (cleanQ.Length > 110)
            cleanQ = cleanQ[..107].TrimEnd() + "...";

        var folder = GetDocsFolderPath();
        var filePath = Path.Combine(folder, "99_BoSung_Tu_KyThuat.md");

        if (!File.Exists(filePath))
        {
            var header =
                """
                # CÂU HỎI NGHIỆP VỤ BỔ SUNG TỪ CÁN BỘ KỸ THUẬT
                *(Tự động tổng hợp từ phản hồi thực tế của cán bộ kỹ thuật HSCBCCVC)*

                """;
            await File.WriteAllTextAsync(filePath, header, System.Text.Encoding.UTF8, ct);
        }

        var section = $"\n## {cleanQ}\n{cleanA}\n";
        await File.AppendAllTextAsync(filePath, section, System.Text.Encoding.UTF8, ct);

        await ScanDocsFolderAsync(ct);

        try
        {
            await SaveAutoBackupSnapshotAsync(maxSnapshots: 5, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể tạo bản sao lưu tự động sau khi học câu mới.");
        }
    }

    public byte[] CreateBackupZipBytes()
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var docsFolder = GetDocsFolderPath();
            if (Directory.Exists(docsFolder))
            {
                foreach (var filePath in Directory.EnumerateFiles(docsFolder, "*.*", SearchOption.AllDirectories))
                {
                    var relPath = Path.GetRelativePath(docsFolder, filePath).Replace('\\', '/');
                    archive.CreateEntryFromFile(filePath, $"TaiLieuHDSD/{relPath}", CompressionLevel.Optimal);
                }
            }

            var guidesFolder = Path.Combine(_env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot"), "guides");
            if (Directory.Exists(guidesFolder))
            {
                foreach (var imgPath in Directory.EnumerateFiles(guidesFolder, "*.*", SearchOption.TopDirectoryOnly))
                {
                    if (imgPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                        imgPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    {
                        var fileName = Path.GetFileName(imgPath);
                        archive.CreateEntryFromFile(imgPath, $"guides/{fileName}", CompressionLevel.Optimal);
                    }
                }
            }
        }

        return ms.ToArray();
    }

    public async Task<string> SaveAutoBackupSnapshotAsync(int maxSnapshots = 5, CancellationToken ct = default)
    {
        var backupDir = Path.Combine(_env.ContentRootPath, "Backups");
        Directory.CreateDirectory(backupDir);

        var vnNow = DateTime.UtcNow.AddHours(7);
        var filePath = Path.Combine(backupDir, $"AutoBackup_{vnNow:yyyyMMdd_HHmmss}.zip");
        var bytes = CreateBackupZipBytes();
        await File.WriteAllBytesAsync(filePath, bytes, ct);

        var oldFiles = Directory.EnumerateFiles(backupDir, "AutoBackup_*.zip", SearchOption.TopDirectoryOnly)
            .Select(f => new FileInfo(f))
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .Skip(Math.Max(1, maxSnapshots))
            .ToList();

        foreach (var old in oldFiles)
        {
            try { old.Delete(); }
            catch { /* non-fatal rotation error */ }
        }

        return filePath;
    }

    private static string ComputeVersionedHash(byte[] bytes)
        => "v4:" + Convert.ToHexString(SHA256.HashData(bytes));

    public async Task<List<KbDocumentModel>> GetDocumentsAsync(CancellationToken ct = default)
    {
        return await _db.KbDocuments
            .Find(_ => true)
            .SortByDescending(x => x.UploadedAt)
            .ToListAsync(ct);
    }

    public async Task<List<KbChunkModel>> GetChunksByDocumentAsync(string documentId, CancellationToken ct = default)
    {
        return await _db.KbChunks
            .Find(x => x.DocumentId == documentId)
            .SortBy(x => x.ChunkIndex)
            .ToListAsync(ct);
    }

    public async Task<bool> DeleteDocumentAsync(string documentId, CancellationToken ct = default)
    {
        await _db.KbChunks.DeleteManyAsync(x => x.DocumentId == documentId, ct);
        var res = await _db.KbDocuments.DeleteOneAsync(x => x.Id == documentId, ct);
        return res.DeletedCount > 0;
    }

    public async Task<List<string>> GetTopTopicsAsync(int limit = 6, CancellationToken ct = default)
    {
        var chunks = await _db.KbChunks
            .Find(_ => true)
            .SortBy(x => x.ChunkIndex)
            .Limit(50)
            .ToListAsync(ct);

        return chunks
            .Select(c => c.SectionTitle)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    public async Task<List<KbSearchHitDto>> SearchAsync(string query, int topK = 4, CancellationToken ct = default)
    {
        var normalizedQuery = DocumentParserService.NormalizeForSearch(query);
        if (string.IsNullOrWhiteSpace(normalizedQuery))
            return [];

        var expandedQuery = DocumentParserService.ExpandWithSynonyms(normalizedQuery);
        var allChunks = await _db.KbChunks.Find(_ => true).ToListAsync(ct);
        if (allChunks.Count == 0)
            return [];

        var rawTokens = expandedQuery
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var queryTokens = rawTokens
            .Where(t => t.Length >= 2 && !StopWords.Contains(t))
            .ToList();

        if (queryTokens.Count == 0)
        {
            queryTokens = rawTokens.Where(t => t.Length >= 2).ToList();
        }

        if (queryTokens.Count == 0)
            return [];

        // Build bigrams from the original normalized query (high precision for Vietnamese compound words like "mat khau", "mau 2c", "anh the")
        var baseWords = normalizedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var bigrams = new List<string>();
        for (var i = 0; i < baseWords.Length - 1; i++)
        {
            if (StopWords.Contains(baseWords[i]) && StopWords.Contains(baseWords[i + 1]))
                continue;
            bigrams.Add($"{baseWords[i]} {baseWords[i + 1]}");
        }

        // Approximate IDF across current chunks so rare technical words rank higher
        var totalDocs = Math.Max(1, allChunks.Count);
        var docFreq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in queryTokens)
        {
            var count = allChunks.Count(c => ContainsWord(c.NormalizedSearchText, token));
            docFreq[token] = Math.Max(1, count);
        }

        var scored = new List<KbSearchHitDto>();

        foreach (var chunk in allChunks)
        {
            var titleNorm = DocumentParserService.NormalizeForSearch(chunk.SectionTitle);
            var textNorm = chunk.NormalizedSearchText;
            var score = 0.0;
            var matchedTokenCount = 0;

            if (normalizedQuery.Length >= 4)
            {
                if (titleNorm.Contains(normalizedQuery, StringComparison.Ordinal))
                    score += 14.0;
                else if (textNorm.Contains(normalizedQuery, StringComparison.Ordinal))
                    score += 9.0;
            }

            foreach (var bigram in bigrams)
            {
                if (titleNorm.Contains(bigram, StringComparison.Ordinal))
                    score += 6.0;
                else if (textNorm.Contains(bigram, StringComparison.Ordinal))
                    score += 3.5;
            }

            foreach (var token in queryTokens)
            {
                var idf = Math.Log((totalDocs + 1.0) / docFreq[token]) + 1.0;
                var inTitle = ContainsWord(titleNorm, token);
                var inText = ContainsWord(textNorm, token);

                if (inTitle)
                {
                    score += 3.2 * idf;
                    matchedTokenCount++;
                }
                else if (inText)
                {
                    score += 1.6 * idf;
                    matchedTokenCount++;
                }
            }

            // Coverage bonus when most meaningful query tokens appear in the same chunk
            if (queryTokens.Count > 0 && matchedTokenCount > 0)
            {
                var coverage = (double)matchedTokenCount / queryTokens.Count;
                score += coverage * 3.0;
            }

            if (score >= 2.8)
            {
                scored.Add(new KbSearchHitDto
                {
                    Chunk = chunk,
                    Score = Math.Round(score, 2)
                });
            }
        }

        return scored
            .OrderByDescending(x => x.Score)
            .Take(topK)
            .ToList();
    }

    public async Task<string> BuildKnowledgeContextAsync(string query, int topK = 3, CancellationToken ct = default)
    {
        var hits = await SearchAsync(query, topK, ct);
        if (hits.Count == 0)
            return string.Empty;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== TRI THỨC LIÊN QUAN TÌM THẤY TRONG CƠ SỞ DỮ LIỆU ===");
        foreach (var hit in hits)
        {
            var chunk = hit.Chunk;
            sb.AppendLine($"[Nguồn: {chunk.DocumentName} | Tiêu đề/Câu hỏi: {chunk.SectionTitle} | Điểm khớp: {hit.Score}]");
            sb.AppendLine(chunk.Content);
            sb.AppendLine("---");
        }
        return sb.ToString().TrimEnd();
    }

    private static bool ContainsWord(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle))
            return false;

        var idx = haystack.IndexOf(needle, StringComparison.Ordinal);
        while (idx >= 0)
        {
            var leftOk = idx == 0 || haystack[idx - 1] == ' ';
            var rightIdx = idx + needle.Length;
            var rightOk = rightIdx == haystack.Length || haystack[rightIdx] == ' ';
            if (leftOk && rightOk)
                return true;

            idx = haystack.IndexOf(needle, idx + 1, StringComparison.Ordinal);
        }

        return false;
    }
}
