using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;
using ZaloBotHSCB.Models;

namespace ZaloBotHSCB.Services;

public partial class DocumentParserService
{
    private const int MaxChunkChars = 1550;
    private const int ChunkOverlapChars = 140;

    private static readonly Dictionary<string, string> DomainSynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mk"] = "mat khau",
        ["pass"] = "mat khau",
        ["password"] = "mat khau",
        ["pwd"] = "mat khau",
        ["reset"] = "reset dat lai khoi phuc mat khau quen mat khau",
        ["tk"] = "tai khoan",
        ["acc"] = "tai khoan",
        ["login"] = "dang nhap",
        ["2c"] = "mau 2c tctw 98 bnv 2008 hop nhat so yeu ly lich",
        ["syll"] = "so yeu ly lich mau 2c hs02 xuat",
        ["hs02"] = "mau hs02 so yeu ly lich xuat",
        ["639"] = "mau 2c hop nhat cong van 639 so yeu ly lich",
        ["hscb"] = "ho so can bo cong chuc vien chuc",
        ["hscbcc"] = "ho so can bo cong chuc vien chuc",
        ["hscbccvc"] = "ho so can bo cong chuc vien chuc",
        ["cbcc"] = "can bo cong chuc vien chuc",
        ["cbccvc"] = "can bo cong chuc vien chuc",
        ["cccd"] = "can cuoc cong dan ten tai khoan",
        ["cmnd"] = "can cuoc cong dan chung minh nhan dan",
        ["4x6"] = "anh the 4x6 anh dai dien logo dang",
        ["avatar"] = "anh the 4x6 anh dai dien logo dang",
        ["hsl"] = "he so luong bac luong qua trinh luong",
        ["ngach"] = "ngach chuc danh nghe nghiep qua trinh luong",
        ["export"] = "xuat file word so yeu ly lich in phieu",
        ["donvi"] = "don vi co quan quan ly su dung hien tai",
        ["dv"] = "don vi co quan",
        ["token"] = "usb token ky so chu ky so safenet",
        ["usb"] = "usb token ky so chu ky so safenet",
        ["safenet"] = "safenet authentication client ky so missing credentials",
        ["signature"] = "signature missing credentials khong co du lieu ky so",
        ["credentials"] = "missing credentials signature khong co du lieu ky so",
        ["nan"] = "nan chua xac dinh khong xac dinh khac danh muc",
        ["xu"] = "khac phuc",
        ["khac"] = "xu ly",
        ["ttcds"] = "trung tam chuyen doi so ho tro quan tri",
        ["bvdn"] = "ngoai danh muc tim kiem don vi",
        ["bvdk"] = "tim kiem nhanh don vi chu cai dau",
        ["skhcn"] = "so khoa hoc va cong nghe tim kiem don vi"
    };

    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".pdf", ".txt", ".md"
    };

    public List<ParsedChunkDto> ParseToChunks(string fileName, Stream contentStream)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var rawText = ext switch
        {
            ".docx" => ExtractDocxText(contentStream),
            ".pdf" => ExtractPdfText(contentStream),
            ".txt" or ".md" => ExtractPlainText(contentStream),
            _ => throw new NotSupportedException($"Định dạng file '{ext}' chưa được hỗ trợ. Hỗ trợ: .docx, .pdf, .txt, .md")
        };

        return SplitIntoSmartChunks(rawText, Path.GetFileNameWithoutExtension(fileName));
    }

    private static string ExtractPlainText(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private static string ExtractDocxText(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        ms.Position = 0;

        using var doc = WordprocessingDocument.Open(ms, false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body is null)
            return string.Empty;

        var sb = new StringBuilder();

        foreach (var child in body.ChildElements)
        {
            if (child is Paragraph p)
            {
                var text = p.InnerText?.Trim();
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                var styleId = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? string.Empty;
                if (styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) ||
                    styleId.Equals("Title", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine();
                    sb.Append("## ").AppendLine(text);
                }
                else
                {
                    sb.AppendLine(text);
                }
            }
            else if (child is Table table)
            {
                foreach (var row in table.Elements<TableRow>())
                {
                    var cells = row.Elements<TableCell>()
                        .Select(c => CollapseSpaces(c.InnerText ?? string.Empty))
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .ToList();

                    if (cells.Count > 0)
                    {
                        sb.AppendLine(string.Join(" | ", cells));
                    }
                }
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private static string ExtractPdfText(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        ms.Position = 0;

        var sb = new StringBuilder();
        using var pdf = PdfDocument.Open(ms);
        foreach (var page in pdf.GetPages())
        {
            var text = page.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                sb.AppendLine(text);
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private static List<ParsedChunkDto> SplitIntoSmartChunks(string rawText, string defaultTitle)
    {
        var result = new List<ParsedChunkDto>();
        if (string.IsNullOrWhiteSpace(rawText))
            return result;

        var normalizedLines = rawText
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim())
            .ToList();

        var sections = new List<(string Title, List<string> Lines)>();
        var hasMarkdownHeadings = normalizedLines.Any(l => l.StartsWith("## ", StringComparison.Ordinal));
        var seenH2 = !hasMarkdownHeadings;
        var currentTitle = defaultTitle;
        var currentLines = new List<string>();

        foreach (var line in normalizedLines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                if (seenH2 && currentLines.Count > 0 && currentLines[^1] != string.Empty)
                    currentLines.Add(string.Empty);
                continue;
            }

            if (IsHeadingLine(line, hasMarkdownHeadings, out var cleanHeading))
            {
                if (seenH2 && currentLines.Any(l => !string.IsNullOrWhiteSpace(l)))
                {
                    sections.Add((currentTitle, currentLines));
                }
                currentLines = [];
                currentTitle = cleanHeading;
                seenH2 = true;
            }
            else if (seenH2)
            {
                currentLines.Add(line);
            }
        }

        if (currentLines.Any(l => !string.IsNullOrWhiteSpace(l)))
        {
            sections.Add((currentTitle, currentLines));
        }

        foreach (var (title, lines) in sections)
        {
            var rawBody = string.Join("\n", lines).Trim();
            if (string.IsNullOrWhiteSpace(rawBody))
                continue;

            var (body, sectionImages) = ExtractMarkdownImages(rawBody);
            if (string.IsNullOrWhiteSpace(body))
                continue;

            if (body.Length <= MaxChunkChars)
            {
                result.Add(new ParsedChunkDto
                {
                    SectionTitle = title,
                    Content = body,
                    Images = sectionImages
                });
                continue;
            }

            // Split oversized sections by paragraph/line with small overlap
            var subChunks = SplitLongText(body, MaxChunkChars, ChunkOverlapChars);
            for (var i = 0; i < subChunks.Count; i++)
            {
                var partTitle = subChunks.Count > 1 ? $"{title} (Phần {i + 1})" : title;
                result.Add(new ParsedChunkDto
                {
                    SectionTitle = partTitle,
                    Content = subChunks[i],
                    Images = i == 0 ? sectionImages : []
                });
            }
        }

        return result;
    }

    private static (string CleanText, List<GuideImageDto> Images) ExtractMarkdownImages(string markdown)
    {
        var images = new List<GuideImageDto>();
        var cleaned = MarkdownImageRegex().Replace(markdown, match =>
        {
            var url = match.Groups["url"].Value.Trim();
            var caption = match.Groups["caption"].Value.Trim();

            if (url.StartsWith("/guides/", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                if (!images.Any(x => string.Equals(x.Url, url, StringComparison.OrdinalIgnoreCase)))
                {
                    images.Add(new GuideImageDto
                    {
                        Url = url,
                        Caption = caption
                    });
                }
            }
            return string.Empty;
        });

        cleaned = MultiBlankLineRegex().Replace(cleaned, "\n\n").Trim();
        return (cleaned, images);
    }

    private static bool IsHeadingLine(string line, bool markdownHeadingMode, out string cleanHeading)
    {
        cleanHeading = line;

        // In Markdown documents with "## " headings, only split on "## " / "### " (skip top "# File Title" preamble)
        if (markdownHeadingMode)
        {
            if (line.StartsWith("## ", StringComparison.Ordinal) || line.StartsWith("### ", StringComparison.Ordinal))
            {
                cleanHeading = line.TrimStart('#').Trim();
                return cleanHeading.Length >= 3 && cleanHeading.Length <= 160;
            }
            return false;
        }

        // Plaintext / DOCX headings: #, ##, ###
        if (line.StartsWith('#'))
        {
            cleanHeading = line.TrimStart('#').Trim();
            return cleanHeading.Length >= 3 && cleanHeading.Length <= 160;
        }

        // Numbered sections like "1. ...", "2.1. ...", "I. ...", "PHẦN 1: ...", "MỤC 2: ...", "HỎI: ...", "CÂU 1: ..."
        if (line.Length <= 150 && HeadingRegex().IsMatch(line))
        {
            // Avoid mistaking "Bước 1: ..." inside a procedure as a brand-new section
            if (StepLineRegex().IsMatch(line))
                return false;

            cleanHeading = line.TrimEnd(':').Trim();
            return true;
        }

        return false;
    }

    private static List<string> SplitLongText(string text, int maxChars, int overlap)
    {
        var chunks = new List<string>();
        var paragraphs = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var current = new StringBuilder();

        foreach (var para in paragraphs)
        {
            if (current.Length + para.Length + 1 > maxChars && current.Length > 0)
            {
                var finished = current.ToString().Trim();
                chunks.Add(finished);

                current.Clear();
                if (finished.Length > overlap)
                {
                    var tail = finished[^overlap..];
                    var firstSpace = tail.IndexOf(' ');
                    if (firstSpace > 0 && firstSpace < tail.Length - 10)
                        tail = tail[(firstSpace + 1)..];
                    current.AppendLine(tail);
                }
            }

            if (para.Length > maxChars)
            {
                // Very long single paragraph: split by sentence/length
                var idx = 0;
                while (idx < para.Length)
                {
                    var take = Math.Min(maxChars, para.Length - idx);
                    var slice = para.Substring(idx, take).Trim();
                    if (!string.IsNullOrWhiteSpace(slice))
                        chunks.Add(slice);
                    idx += Math.Max(1, take - overlap);
                }
            }
            else
            {
                current.AppendLine(para);
            }
        }

        if (current.Length > 0)
        {
            var last = current.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(last))
                chunks.Add(last);
        }

        return chunks;
    }

    public static string NormalizeForSearch(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var lowered = input
            .Replace('đ', 'd')
            .Replace('Đ', 'd')
            .ToLowerInvariant();

        var decomposed = lowered.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);

        foreach (var c in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark)
                continue;

            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
            }
            else
            {
                sb.Append(' ');
            }
        }

        return CollapseSpaces(sb.ToString());
    }

    public static string ExpandWithSynonyms(string normalizedText)
    {
        if (string.IsNullOrWhiteSpace(normalizedText))
            return string.Empty;

        var tokens = normalizedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var extra = new List<string>();

        foreach (var token in tokens)
        {
            if (DomainSynonyms.TryGetValue(token, out var expanded))
            {
                extra.Add(expanded);
            }
        }

        return extra.Count == 0
            ? normalizedText
            : $"{normalizedText} {string.Join(' ', extra)}";
    }

    private static string CollapseSpaces(string text)
        => MultiSpaceRegex().Replace(text, " ").Trim();

    [GeneratedRegex(@"^((PHẦN|MỤC|CHƯƠNG|CÂU|HỎI|LỖI)\s+[0-9IVX]+[\.\:\-]?\s+.+|([0-9]{1,2}|[IVX]{1,4})\.\s+\S.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^(bước|step)\s*[0-9]+", RegexOptions.IgnoreCase)]
    private static partial Regex StepLineRegex();

    [GeneratedRegex(@"!\[(?<caption>[^\]]*)\]\((?<url>[^)\s]+)\)")]
    private static partial Regex MarkdownImageRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex MultiBlankLineRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();
}
