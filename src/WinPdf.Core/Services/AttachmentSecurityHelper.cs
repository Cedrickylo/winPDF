namespace WinPdf.Core.Services;

/// <summary>
/// Security guard preventing direct shell execution of dangerous executable/script PDF attachments.
/// </summary>
public static class AttachmentSecurityHelper
{
    private static readonly HashSet<string> DangerousExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".bat", ".cmd", ".ps1", ".vbs", ".vbe",
        ".js", ".jse", ".wsf", ".scr", ".com", ".pif", ".hta",
        ".reg", ".lnk", ".jar", ".dll", ".cpl", ".msc", ".sh"
    };

    public static IReadOnlySet<string> BlockedExtensions => DangerousExtensions;

    /// <summary>
    /// Returns true if the filename has a dangerous or executable extension that must never be
    /// launched directly via <c>UseShellExecute = true</c>.
    /// </summary>
    public static bool IsDangerousAttachment(string? fileNameOrPath, out string normalizedExtension)
    {
        normalizedExtension = string.Empty;
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
            return false;

        // Strip trailing dots/spaces because Windows Shell normalizes them on launch (e.g. "payload.exe .")
        var name = Path.GetFileName(fileNameOrPath).TrimEnd('.', ' ');
        var ext = Path.GetExtension(name);
        if (string.IsNullOrEmpty(ext))
            return false;

        normalizedExtension = ext.ToLowerInvariant();
        return DangerousExtensions.Contains(normalizedExtension);
    }

    public static bool IsDangerousAttachment(string? fileNameOrPath) =>
        IsDangerousAttachment(fileNameOrPath, out _);
}
