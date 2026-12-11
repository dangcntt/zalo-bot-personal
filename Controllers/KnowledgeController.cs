using Microsoft.AspNetCore.Mvc;
using ZaloBotHSCB.Models;
using ZaloBotHSCB.Services;

namespace ZaloBotHSCB.Controllers;

[ApiController]
[Route("api/kb")]
public class KnowledgeController : ControllerBase
{
    private readonly KnowledgeBaseService _kb;

    public KnowledgeController(KnowledgeBaseService kb)
    {
        _kb = kb;
    }

    [HttpGet("documents")]
    public async Task<IActionResult> GetDocuments(CancellationToken ct)
    {
        var docs = await _kb.GetDocumentsAsync(ct);
        return Ok(new
        {
            docsFolder = _kb.GetDocsFolderPath(),
            items = docs
        });
    }

    [HttpGet("documents/{id}/chunks")]
    public async Task<IActionResult> GetChunks(string id, CancellationToken ct)
    {
        var chunks = await _kb.GetChunksByDocumentAsync(id, ct);
        return Ok(chunks);
    }

    [HttpPost("upload")]
    [RequestSizeLimit(30_000_000)]
    public async Task<IActionResult> Upload([FromForm] List<IFormFile> files, CancellationToken ct)
    {
        if (files is null || files.Count == 0)
            return BadRequest(new { message = "Vui lòng chọn ít nhất 1 file (.docx, .pdf, .txt, .md)." });

        var uploaded = new List<KbDocumentModel>();
        var errors = new List<string>();

        foreach (var file in files)
        {
            if (file.Length == 0)
                continue;

            try
            {
                await using var stream = file.OpenReadStream();
                var doc = await _kb.IngestFileAsync(file.FileName, stream, file.Length, source: "Upload", ct);
                uploaded.Add(doc);
            }
            catch (Exception ex)
            {
                errors.Add($"{file.FileName}: {ex.Message}");
            }
        }

        return Ok(new
        {
            message = $"Đã nạp thành công {uploaded.Count} tài liệu HDSD.",
            uploaded,
            errors
        });
    }

    [HttpPost("scan-folder")]
    public async Task<IActionResult> ScanFolder(CancellationToken ct)
    {
        var (imported, skipped, errors) = await _kb.ScanDocsFolderAsync(ct);
        return Ok(new
        {
            message = $"Đã quét thư mục TaiLieuHDSD: nạp mới/cập nhật {imported} file, giữ nguyên {skipped} file chưa đổi.",
            docsFolder = _kb.GetDocsFolderPath(),
            imported,
            skipped,
            errors
        });
    }

    [HttpPost("delete")]
    public async Task<IActionResult> Delete([FromBody] DeleteDocumentRequestDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Id))
            return BadRequest(new { message = "Thiếu ID tài liệu cần xóa." });

        var deleted = await _kb.DeleteDocumentAsync(dto.Id, ct);
        if (!deleted)
            return NotFound(new { message = "Không tìm thấy tài liệu." });

        return Ok(new { message = "Đã xóa tài liệu và toàn bộ đoạn kiến thức liên quan." });
    }

    [HttpPost("learn")]
    public async Task<IActionResult> Learn([FromBody] LearnQaDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Question) || string.IsNullOrWhiteSpace(dto.Answer))
            return BadRequest(new { message = "Vui lòng nhập đầy đủ câu hỏi và câu trả lời." });

        await _kb.AppendLearnedQaAsync(dto.Question, dto.Answer, ct);
        return Ok(new { message = "Đã lưu thành công câu hỏi và câu trả lời vào kho tri thức DB." });
    }

    [HttpGet("search")]
    public async Task<IActionResult> Search([FromQuery] string q, [FromQuery] int top = 3, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(q))
            return BadRequest(new { message = "Từ khóa tìm kiếm không được để trống." });

        var hits = await _kb.SearchAsync(q, top, ct);
        var context = await _kb.BuildKnowledgeContextAsync(q, top, ct);

        return Ok(new
        {
            query = q,
            totalHits = hits.Count,
            hits,
            formattedContext = context
        });
    }

    [HttpGet("backup-zip")]
    public IActionResult DownloadBackupZip()
    {
        var bytes = _kb.CreateBackupZipBytes();
        var fileName = $"ZaloBotHSCB_Backup_{DateTime.UtcNow.AddHours(7):yyyyMMdd_HHmm}.zip";
        return File(bytes, "application/zip", fileName);
    }
}

public class LearnQaDto
{
    public string Question { get; set; } = string.Empty;
    public string Answer { get; set; } = string.Empty;
}
