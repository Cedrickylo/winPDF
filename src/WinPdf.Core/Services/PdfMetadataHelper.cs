using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using PdfSharp.Pdf;

namespace WinPdf.Core.Services;

/// <summary>
/// Centralizes WinPDF version resolution, PDF document metadata assignment (Title, Author,
/// Subject, Keywords, Creator), and safe PDF-spec-compliant <c>/Producer</c> branding on save.
/// </summary>
public static partial class PdfMetadataHelper
{
    public const string AppName = "WinPDF";

    /// <summary>
    /// Returns the clean semantic version string from assembly metadata (stamped from the Git
    /// release tag during CI and local builds), e.g. <c>1.0.7</c>. Never returns a hardcoded version.
    /// </summary>
    public static string GetAppVersion(Assembly? assembly = null)
    {
        var target = assembly ?? typeof(PdfMetadataHelper).Assembly;
        var info = target.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIdx = info.IndexOf('+');
            var clean = (plusIdx >= 0 ? info[..plusIdx] : info).Trim().TrimStart('v', 'V');
            if (!string.IsNullOrWhiteSpace(clean))
                return clean;
        }

        var asmVer = target.GetName().Version;
        if (asmVer is not null)
        {
            var build = Math.Max(0, asmVer.Build);
            return asmVer.Revision > 0
                ? $"{asmVer.Major}.{asmVer.Minor}.{build}.{asmVer.Revision}"
                : $"{asmVer.Major}.{asmVer.Minor}.{build}";
        }

        return string.Empty;
    }

    /// <summary>
    /// Returns the UI display version (e.g. <c>v1.0.7</c>) derived from the Git-tag-stamped assembly version.
    /// </summary>
    public static string GetAppVersionDisplay(Assembly? assembly = null)
    {
        var ver = GetAppVersion(assembly);
        return string.IsNullOrWhiteSpace(ver) ? AppName : $"v{ver}";
    }

    /// <summary>
    /// Returns the PDF Application / Producer brand string (e.g. <c>WinPDF 1.0.7</c>).
    /// </summary>
    public static string GetAppBrand(Assembly? assembly = null)
    {
        var ver = GetAppVersion(assembly);
        return string.IsNullOrWhiteSpace(ver) ? AppName : $"{AppName} {ver}";
    }

    /// <summary>
    /// Populates standard PDF Info dictionary fields for a newly created document and stamps
    /// WinPDF as the Application (<c>/Creator</c>).
    /// </summary>
    public static void ApplyCreationMetadata(
        PdfDocument doc,
        string? title,
        string? author = null,
        string? subject = null,
        string? keywords = null)
    {
        ArgumentNullException.ThrowIfNull(doc);

        if (!string.IsNullOrWhiteSpace(title))
            doc.Info.Title = title.Trim();
        if (!string.IsNullOrWhiteSpace(author))
            doc.Info.Author = author.Trim();
        if (!string.IsNullOrWhiteSpace(subject))
            doc.Info.Subject = subject.Trim();
        if (!string.IsNullOrWhiteSpace(keywords))
            doc.Info.Keywords = keywords.Trim();

        doc.Info.Creator = GetAppBrand();
    }

    /// <summary>
    /// Copies standard PDF document metadata (Title, Author, Subject, Keywords, Creator) between documents.
    /// </summary>
    public static void CopyMetadata(PdfDocument source, PdfDocument target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        if (!string.IsNullOrWhiteSpace(source.Info.Title)) target.Info.Title = source.Info.Title;
        if (!string.IsNullOrWhiteSpace(source.Info.Author)) target.Info.Author = source.Info.Author;
        if (!string.IsNullOrWhiteSpace(source.Info.Subject)) target.Info.Subject = source.Info.Subject;
        if (!string.IsNullOrWhiteSpace(source.Info.Keywords)) target.Info.Keywords = source.Info.Keywords;
        if (!string.IsNullOrWhiteSpace(source.Info.Creator)) target.Info.Creator = source.Info.Creator;
    }

    /// <summary>
    /// Ensures <c>/Creator</c> defaults to WinPDF (unless already set by a third-party app),
    /// saves the <see cref="PdfDocument"/>, and rewrites the <c>/Producer</c> entry inside the
    /// <c>/Info</c> indirect object from PDFsharp to WinPDF while keeping the <c>xref</c> table valid.
    /// Encrypted PDFs keep their native <c>/Creator</c> branding and skip post-save byte rewriting.
    /// </summary>
    public static void SaveBranded(PdfDocument doc, string outputPath, string? brandOverride = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var brand = string.IsNullOrWhiteSpace(brandOverride) ? GetAppBrand() : brandOverride.Trim();

        // Populate /Creator if unset or previously stamped with PDFsharp's default string;
        // preserve third-party Creator values (e.g., Microsoft Word) on edited external PDFs.
        var existingCreator = doc.Info.Creator;
        if (string.IsNullOrWhiteSpace(existingCreator) ||
            existingCreator.StartsWith("PDFsharp", StringComparison.OrdinalIgnoreCase))
        {
            doc.Info.Creator = brand;
        }

        using var ms = new MemoryStream();
        doc.Save(ms, closeStream: false);
        var rawBytes = ms.ToArray();
        var brandedBytes = RewriteProducerInPdfBytes(rawBytes, brand);

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllBytes(outputPath, brandedBytes);
    }

    /// <summary>
    /// Safely rewrites the <c>/Producer</c> value inside the PDF's <c>/Info</c> indirect object,
    /// maintaining exact <c>xref</c> and <c>startxref</c> byte offsets.
    /// Returns the original byte array untouched if the PDF is encrypted or uses a non-classic xref structure.
    /// </summary>
    public static byte[] RewriteProducerInPdfBytes(byte[] pdfBytes, string brand)
    {
        if (pdfBytes is null || pdfBytes.Length < 64 || string.IsNullOrWhiteSpace(brand))
            return pdfBytes ?? [];

        try
        {
            // 1. Locate startxref near end of file
            var tailStart = Math.Max(0, pdfBytes.Length - 4096);
            var tailText = Encoding.Latin1.GetString(pdfBytes, tailStart, pdfBytes.Length - tailStart);

            var startXrefMatches = StartXrefRegex().Matches(tailText);
            if (startXrefMatches.Count == 0) return pdfBytes;

            var lastStartXref = startXrefMatches[^1];
            if (!int.TryParse(lastStartXref.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var xrefOffset))
                return pdfBytes;
            if (xrefOffset <= 0 || xrefOffset >= pdfBytes.Length)
                return pdfBytes;

            // Verify classic uncompressed xref table (PDFsharp always emits classic "xref")
            if (xrefOffset + 4 > pdfBytes.Length ||
                pdfBytes[xrefOffset] != (byte)'x' ||
                pdfBytes[xrefOffset + 1] != (byte)'r' ||
                pdfBytes[xrefOffset + 2] != (byte)'e' ||
                pdfBytes[xrefOffset + 3] != (byte)'f')
            {
                return pdfBytes;
            }

            // 2. Parse trailer dictionary between xrefOffset and startxref
            var startXrefAbsPos = tailStart + lastStartXref.Index;
            if (startXrefAbsPos <= xrefOffset) return pdfBytes;

            var xrefToTrailerText = Encoding.Latin1.GetString(pdfBytes, xrefOffset, startXrefAbsPos - xrefOffset);
            var trailerIdx = xrefToTrailerText.LastIndexOf("trailer", StringComparison.Ordinal);
            if (trailerIdx < 0) return pdfBytes;

            var trailerSection = xrefToTrailerText[trailerIdx..];

            // Skip encrypted PDFs because /Info string literals are encrypted under the security handler
            if (trailerSection.Contains("/Encrypt", StringComparison.Ordinal))
                return pdfBytes;

            var infoRefMatch = InfoRefRegex().Match(trailerSection);
            if (!infoRefMatch.Success) return pdfBytes;

            var infoObjNum = int.Parse(infoRefMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            var infoGenNum = int.Parse(infoRefMatch.Groups[2].Value, CultureInfo.InvariantCulture);

            // 3. Parse xref entries to find exact byte offset of the /Info indirect object
            var xrefTableText = xrefToTrailerText[..trailerIdx];
            if (!TryFindXrefObjectOffset(xrefTableText, infoObjNum, out var infoObjOffset))
                return pdfBytes;
            if (infoObjOffset < 0 || infoObjOffset >= xrefOffset)
                return pdfBytes;

            // 4. Find bounds of the /Info indirect object ("<num> <gen> obj" ... "endobj")
            var objSliceLen = Math.Min(xrefOffset - infoObjOffset, 65536);
            var objSliceText = Encoding.Latin1.GetString(pdfBytes, infoObjOffset, objSliceLen);
            var expectedHeader = $"{infoObjNum} {infoGenNum} obj";
            if (!objSliceText.StartsWith(expectedHeader, StringComparison.Ordinal))
                return pdfBytes;

            var endObjRel = objSliceText.IndexOf("endobj", StringComparison.Ordinal);
            if (endObjRel < 0) return pdfBytes;

            // 5. Find /Producer token strictly inside the /Info dictionary
            var infoObjText = objSliceText[..endObjRel];
            if (!TryLocateProducerValueToken(infoObjText, out var relTokenStart, out var relTokenEnd, out var existingProducer))
                return pdfBytes;

            var targetProducer = ComputeTargetProducer(existingProducer, brand);
            var encodedToken = EncodePdfStringToken(targetProducer);
            var newTokenBytes = Encoding.Latin1.GetBytes(encodedToken);

            var absTokenStart = infoObjOffset + relTokenStart;
            var absTokenEnd = infoObjOffset + relTokenEnd;
            var oldTokenLen = absTokenEnd - absTokenStart;
            var delta = newTokenBytes.Length - oldTokenLen;

            // 6a. Fast path (delta <= 0): in-place write + ASCII space padding outside the closing delimiter.
            // Zero byte offsets shift anywhere in the file.
            if (delta <= 0)
            {
                var result = new byte[pdfBytes.Length];
                Buffer.BlockCopy(pdfBytes, 0, result, 0, pdfBytes.Length);
                Buffer.BlockCopy(newTokenBytes, 0, result, absTokenStart, newTokenBytes.Length);
                for (var i = absTokenStart + newTokenBytes.Length; i < absTokenEnd; i++)
                    result[i] = (byte)' ';
                return result;
            }

            // 6b. Expansion path (delta > 0): splice longer token and shift subsequent xref offsets + startxref.
            var expanded = new byte[pdfBytes.Length + delta];
            Buffer.BlockCopy(pdfBytes, 0, expanded, 0, absTokenStart);
            Buffer.BlockCopy(newTokenBytes, 0, expanded, absTokenStart, newTokenBytes.Length);
            Buffer.BlockCopy(pdfBytes, absTokenEnd, expanded, absTokenStart + newTokenBytes.Length, pdfBytes.Length - absTokenEnd);

            var newXrefOffset = xrefOffset > absTokenStart ? xrefOffset + delta : xrefOffset;
            var newTrailerAbsPos = newXrefOffset + trailerIdx;

            // Update 10-digit xref offsets for every active object located after absTokenStart
            UpdateXrefOffsetsInPlace(expanded, newXrefOffset, newTrailerAbsPos, absTokenStart, delta);

            // Rewrite startxref integer at the tail
            var newStartXrefAbsPos = startXrefAbsPos + delta;
            var newTailPrefix = expanded.AsSpan(0, newStartXrefAbsPos);
            var oldStartXrefBlock = Encoding.Latin1.GetString(expanded, newStartXrefAbsPos, expanded.Length - newStartXrefAbsPos);
            var updatedStartXrefBlock = StartXrefRegex().Replace(
                oldStartXrefBlock,
                m =>
                {
                    var full = m.Value;
                    var numGroup = m.Groups[1];
                    var relStart = numGroup.Index - m.Index;
                    return full[..relStart] + newXrefOffset.ToString(CultureInfo.InvariantCulture) + full[(relStart + numGroup.Length)..];
                },
                count: 1);
            var updatedTailBytes = Encoding.Latin1.GetBytes(updatedStartXrefBlock);

            var finalBytes = new byte[newTailPrefix.Length + updatedTailBytes.Length];
            newTailPrefix.CopyTo(finalBytes);
            Buffer.BlockCopy(updatedTailBytes, 0, finalBytes, newTailPrefix.Length, updatedTailBytes.Length);
            return finalBytes;
        }
        catch
        {
            return pdfBytes;
        }
    }

    private static string ComputeTargetProducer(string existingProducer, string brand)
    {
        if (string.IsNullOrWhiteSpace(existingProducer))
            return brand;

        // PDFsharp writes: "PDFsharp 6.2.4" or "PDFsharp 6.2.4 (Original: <orig>)"
        var originalMatch = OriginalProducerRegex().Match(existingProducer);
        if (originalMatch.Success)
        {
            var original = originalMatch.Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(original) ||
                original.StartsWith(AppName, StringComparison.OrdinalIgnoreCase) ||
                original.StartsWith("PDFsharp", StringComparison.OrdinalIgnoreCase))
            {
                return brand;
            }

            return $"{brand} (Original: {original})";
        }

        if (existingProducer.StartsWith("PDFsharp", StringComparison.OrdinalIgnoreCase) ||
            existingProducer.StartsWith(AppName, StringComparison.OrdinalIgnoreCase))
        {
            return brand;
        }

        return brand;
    }

    private static bool TryFindXrefObjectOffset(string xrefTableText, int targetObjNum, out int offset)
    {
        offset = -1;
        var pos = 0;

        // Skip leading "xref" line
        var firstNl = xrefTableText.IndexOf('\n', pos);
        if (firstNl < 0) return false;
        pos = firstNl + 1;

        while (pos < xrefTableText.Length)
        {
            var lineEnd = xrefTableText.IndexOf('\n', pos);
            var line = (lineEnd >= 0 ? xrefTableText[pos..lineEnd] : xrefTableText[pos..]).Trim();
            pos = lineEnd >= 0 ? lineEnd + 1 : xrefTableText.Length;

            if (string.IsNullOrWhiteSpace(line)) continue;

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 ||
                !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var startObj) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                if (pos >= xrefTableText.Length) return false;
                var entryEnd = xrefTableText.IndexOf('\n', pos);
                var entryLine = entryEnd >= 0 ? xrefTableText[pos..entryEnd] : xrefTableText[pos..];
                pos = entryEnd >= 0 ? entryEnd + 1 : xrefTableText.Length;

                if (startObj + i == targetObjNum)
                {
                    var trimmed = entryLine.Trim();
                    if (trimmed.Length >= 18 && trimmed[^1] == 'n' &&
                        int.TryParse(trimmed[..10], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedOffset))
                    {
                        offset = parsedOffset;
                        return true;
                    }
                    return false;
                }
            }
        }

        return false;
    }

    private static void UpdateXrefOffsetsInPlace(byte[] pdfBytes, int xrefStart, int xrefEnd, int editPos, int delta)
    {
        var pos = xrefStart;
        // Skip "xref" line
        while (pos < xrefEnd && pdfBytes[pos] != (byte)'\n') pos++;
        if (pos < xrefEnd) pos++;

        while (pos < xrefEnd)
        {
            var lineStart = pos;
            while (pos < xrefEnd && pdfBytes[pos] != (byte)'\n') pos++;
            var lineEnd = pos;
            if (pos < xrefEnd) pos++;

            var lineLen = lineEnd - lineStart;
            if (lineLen < 18) continue;

            // Classic xref entry format: "0000000123 00000 n" (10 digits, space, 5 digits, space, 'n'/'f')
            if (pdfBytes[lineStart + 10] == (byte)' ' &&
                pdfBytes[lineStart + 16] == (byte)' ' &&
                pdfBytes[lineStart + 17] == (byte)'n')
            {
                var offsetStr = Encoding.ASCII.GetString(pdfBytes, lineStart, 10);
                if (int.TryParse(offsetStr, NumberStyles.None, CultureInfo.InvariantCulture, out var entryOffset) &&
                    entryOffset > editPos)
                {
                    var shifted = (entryOffset + delta).ToString("D10", CultureInfo.InvariantCulture);
                    Encoding.ASCII.GetBytes(shifted, 0, 10, pdfBytes, lineStart);
                }
            }
        }
    }

    private static bool TryLocateProducerValueToken(
        string infoObjText,
        out int tokenStart,
        out int tokenEnd,
        out string decodedValue)
    {
        tokenStart = -1;
        tokenEnd = -1;
        decodedValue = string.Empty;

        const string key = "/Producer";
        var searchFrom = 0;
        while (searchFrom < infoObjText.Length)
        {
            var keyIdx = infoObjText.IndexOf(key, searchFrom, StringComparison.Ordinal);
            if (keyIdx < 0) return false;

            var afterKey = keyIdx + key.Length;
            // Ensure /Producer isn't a prefix of a longer name like /ProducerEx
            if (afterKey < infoObjText.Length && !IsPdfDelimiterOrWhitespace(infoObjText[afterKey]))
            {
                searchFrom = afterKey;
                continue;
            }

            // Skip optional whitespace between /Producer and value token
            var valPos = afterKey;
            while (valPos < infoObjText.Length && char.IsWhiteSpace(infoObjText[valPos]))
                valPos++;

            if (valPos >= infoObjText.Length) return false;

            if (infoObjText[valPos] == '(')
            {
                // Parse PDF literal string handling balanced parens and backslash escapes
                var depth = 0;
                var i = valPos;
                var sb = new StringBuilder();
                while (i < infoObjText.Length)
                {
                    var ch = infoObjText[i];
                    if (ch == '\\' && i + 1 < infoObjText.Length)
                    {
                        var next = infoObjText[i + 1];
                        sb.Append(next switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            'b' => '\b',
                            'f' => '\f',
                            _ => next
                        });
                        i += 2;
                        continue;
                    }
                    if (ch == '(')
                    {
                        if (depth > 0) sb.Append(ch);
                        depth++;
                        i++;
                        continue;
                    }
                    if (ch == ')')
                    {
                        depth--;
                        i++;
                        if (depth == 0)
                        {
                            tokenStart = valPos;
                            tokenEnd = i;
                            decodedValue = sb.ToString();
                            return true;
                        }
                        sb.Append(ch);
                        continue;
                    }

                    sb.Append(ch);
                    i++;
                }
                return false;
            }

            if (infoObjText[valPos] == '<' && (valPos + 1 >= infoObjText.Length || infoObjText[valPos + 1] != '<'))
            {
                var closeIdx = infoObjText.IndexOf('>', valPos + 1);
                if (closeIdx < 0) return false;
                tokenStart = valPos;
                tokenEnd = closeIdx + 1;
                decodedValue = DecodePdfHexString(infoObjText[(valPos + 1)..closeIdx]);
                return true;
            }

            return false;
        }

        return false;
    }

    private static bool IsPdfDelimiterOrWhitespace(char c) =>
        char.IsWhiteSpace(c) || c is '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%';

    private static string DecodePdfHexString(string hex)
    {
        var clean = new StringBuilder(hex.Length);
        foreach (var ch in hex)
        {
            if (!char.IsWhiteSpace(ch)) clean.Append(ch);
        }
        if (clean.Length % 2 != 0) clean.Append('0');

        var bytes = new byte[clean.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(clean.ToString(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                return string.Empty;
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        return Encoding.Latin1.GetString(bytes);
    }

    private static string EncodePdfStringToken(string value)
    {
        var asciiOnly = true;
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch > 0x7E)
            {
                asciiOnly = false;
                break;
            }
        }

        if (asciiOnly)
        {
            var sb = new StringBuilder(value.Length + 2);
            sb.Append('(');
            foreach (var ch in value)
            {
                if (ch is '\\' or '(' or ')')
                    sb.Append('\\');
                sb.Append(ch);
            }
            sb.Append(')');
            return sb.ToString();
        }

        // UTF-16BE BOM hex string for any non-ASCII brand strings
        var utf16 = Encoding.BigEndianUnicode.GetBytes(value);
        var hex = new StringBuilder(utf16.Length * 2 + 6);
        hex.Append("<FEFF");
        foreach (var b in utf16)
            hex.Append(b.ToString("X2", CultureInfo.InvariantCulture));
        hex.Append('>');
        return hex.ToString();
    }

    [GeneratedRegex(@"startxref\s+(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex StartXrefRegex();

    [GeneratedRegex(@"/Info\s+(\d+)\s+(\d+)\s+R", RegexOptions.CultureInvariant)]
    private static partial Regex InfoRefRegex();

    [GeneratedRegex(@"^PDFsharp\b.*?\(Original:\s*(.+)\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OriginalProducerRegex();
}
