using System.Text;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Sanitizes text extracted from PDFium: strips NUL and non-whitespace control characters,
/// normalizes to Unicode NFC, preserves logical RTL bidi ordering and CJK characters,
/// and detects likely corrupt or missing ToUnicode CMap tables.
/// </summary>
public static class PdfTextSanitizer
{
    public const double CorruptEncodingThresholdRatio = 0.25;
    public const int CorruptEncodingMinNonWhitespaceChars = 4;

    public static string Sanitize(string? raw, bool preserveLineBreaks, out bool hasSuspectEncoding)
    {
        hasSuspectEncoding = false;
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        var nonWhitespace = 0;
        var suspectChars = 0;

        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];

            if (c == '\0' || c == '\uFFFE' || c == '\uFFFF')
                continue;

            // Preserve line breaks when requested; collapse to single space otherwise.
            if (c == '\r')
            {
                if (i + 1 < raw.Length && raw[i + 1] == '\n')
                    i++;
                if (preserveLineBreaks)
                    sb.Append(Environment.NewLine);
                else
                    sb.Append(' ');
                continue;
            }
            if (c == '\n')
            {
                if (preserveLineBreaks)
                    sb.Append(Environment.NewLine);
                else
                    sb.Append(' ');
                continue;
            }
            if (c == '\t')
            {
                sb.Append(preserveLineBreaks ? '\t' : ' ');
                continue;
            }

            // Strip C0 and C1 control garbage
            if (c < 0x20 || (c >= 0x7F && c <= 0x9F))
                continue;

            // Track suspect ToUnicode mapping artifacts: Unicode replacement char or BMP Private Use Area
            if (!char.IsWhiteSpace(c))
            {
                nonWhitespace++;
                if (c == '\uFFFD' || (c >= '\uE000' && c <= '\uF8FF'))
                {
                    suspectChars++;
                }
            }

            sb.Append(c);
        }

        if (nonWhitespace >= CorruptEncodingMinNonWhitespaceChars &&
            (double)suspectChars / nonWhitespace >= CorruptEncodingThresholdRatio)
        {
            hasSuspectEncoding = true;
        }

        if (sb.Length == 0)
            return string.Empty;

        var cleaned = sb.ToString();
        try
        {
            return cleaned.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Unpaired surrogate in malformed PDF text stream: fall back without crashing
            return cleaned;
        }
    }

    public static string NormalizeSearchQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return string.Empty;

        try
        {
            return query.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return query;
        }
    }
}
