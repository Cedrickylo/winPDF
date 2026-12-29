using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;

namespace WinPdf.Core.Services;

public sealed class RecoveryFormFieldValue
{
    public string Name { get; set; } = string.Empty;
    public PdfFormFieldKind Kind { get; set; }
    public string TextValue { get; set; } = string.Empty;
    public bool BoolValue { get; set; }
}

public sealed class RecoveryManifest
{
    public string RecoveryId { get; set; } = string.Empty;
    public string DisplayTitle { get; set; } = string.Empty;
    public string? OriginalFilePath { get; set; }
    public string? LegacyDraftSourcePath { get; set; }
    public bool IsUnsavedDraft { get; set; }
    public bool HasBakedDocumentEdits { get; set; }
    public bool IsPasswordProtected { get; set; }
    public string BasePdfFileName { get; set; } = "base.pdf";
    public int PageCount { get; set; }
    public int CurrentPageNumber { get; set; } = 1;
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset LastUpdatedUtc { get; set; }
    public int OwnerProcessId { get; set; }
    public List<AnnotationItem> Annotations { get; set; } = [];
    public List<RecoveryFormFieldValue> FormFieldValues { get; set; } = [];
    public List<PdfCommentDraft> PendingComments { get; set; } = [];
}

public sealed record RecoveryEntry(RecoveryManifest Manifest, string EntryDirectory, string BasePdfPath)
{
    public string RecoveryId => Manifest.RecoveryId;
    public string DisplayTitle => Manifest.DisplayTitle;
    public bool IsUnsavedDraft => Manifest.IsUnsavedDraft;
    public string KindBadge => Manifest.IsUnsavedDraft ? "Unsaved draft" : "Unsaved edits";

    public string Subtitle
    {
        get
        {
            var pages = Manifest.PageCount == 1 ? "1 page" : $"{Manifest.PageCount} pages";
            var when = Manifest.LastUpdatedUtc.ToLocalTime().ToString("g");
            if (Manifest.IsUnsavedDraft)
                return $"Unsaved draft · {pages} · {when}";
            return $"Unsaved edits · {pages} · {when}";
        }
    }

    public string LocationHint => Manifest.IsUnsavedDraft
        ? "Recovered from temporary snapshot"
        : (Manifest.OriginalFilePath ?? Manifest.DisplayTitle);
}

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(RecoveryManifest))]
internal partial class RecoveryJsonContext : JsonSerializerContext;

/// <summary>
/// Crash-safe, atomic auto-recovery store for unsaved PDF drafts and unsaved edits to existing PDFs.
/// Each open document tab maintains a self-contained snapshot folder under LocalApplicationData\WinPdf\Recovery\&lt;id&gt;\.
/// Snapshots are deleted ONLY when the user explicitly saves or discards a document; any unexpected exit
/// (crash, kill, power loss, Windows shutdown) leaves snapshots intact for automatic recovery on next launch.
/// </summary>
public static partial class RecoveryStore
{
    private const string ManifestFileName = "manifest.json";
    private const string BasePdfDefaultName = "base.pdf";
    private const string DpapiEnvelopePrefix = "WINPDF_DPAPI_V1:";
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("WinPdf.RecoveryStore.v1");
    private const uint CryptProtectUiForbidden = 0x1u;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int CbData;
        public IntPtr PbData;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CryptProtectData(
        DataBlob* pDataIn,
        IntPtr szDataDescr,
        DataBlob* pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        DataBlob* pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CryptUnprotectData(
        DataBlob* pDataIn,
        IntPtr ppszDataDescr,
        DataBlob* pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        DataBlob* pDataOut);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr LocalFree(IntPtr hMem);

    /// <summary>
    /// Encrypts recovery payload bytes with current-user Windows DPAPI (<c>DataProtectionScope.CurrentUser</c>).
    /// </summary>
    internal static unsafe byte[] ProtectCurrentUser(ReadOnlySpan<byte> plaintext)
    {
        if (plaintext.IsEmpty) return [];
        fixed (byte* inPtr = plaintext)
        fixed (byte* entPtr = DpapiEntropy)
        {
            var inBlob = new DataBlob { CbData = plaintext.Length, PbData = (IntPtr)inPtr };
            var entBlob = new DataBlob { CbData = DpapiEntropy.Length, PbData = (IntPtr)entPtr };
            DataBlob outBlob = default;

            if (!CryptProtectData(&inBlob, IntPtr.Zero, &entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, &outBlob))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DPAPI CryptProtectData failed.");

            try
            {
                var result = new byte[outBlob.CbData];
                if (outBlob.CbData > 0)
                    Marshal.Copy(outBlob.PbData, result, 0, outBlob.CbData);
                return result;
            }
            finally
            {
                if (outBlob.PbData != IntPtr.Zero)
                    LocalFree(outBlob.PbData);
            }
        }
    }

    /// <summary>
    /// Decrypts current-user Windows DPAPI recovery payload bytes.
    /// </summary>
    internal static unsafe byte[] UnprotectCurrentUser(ReadOnlySpan<byte> ciphertext)
    {
        if (ciphertext.IsEmpty) return [];
        fixed (byte* inPtr = ciphertext)
        fixed (byte* entPtr = DpapiEntropy)
        {
            var inBlob = new DataBlob { CbData = ciphertext.Length, PbData = (IntPtr)inPtr };
            var entBlob = new DataBlob { CbData = DpapiEntropy.Length, PbData = (IntPtr)entPtr };
            DataBlob outBlob = default;

            if (!CryptUnprotectData(&inBlob, IntPtr.Zero, &entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, &outBlob))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DPAPI CryptUnprotectData failed.");

            try
            {
                var result = new byte[outBlob.CbData];
                if (outBlob.CbData > 0)
                    Marshal.Copy(outBlob.PbData, result, 0, outBlob.CbData);
                return result;
            }
            finally
            {
                if (outBlob.PbData != IntPtr.Zero)
                    LocalFree(outBlob.PbData);
            }
        }
    }

    private static string EncodeManifestForDisk(RecoveryManifest manifest)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, RecoveryJsonContext.Default.RecoveryManifest);
        var protectedBytes = ProtectCurrentUser(jsonBytes);
        return DpapiEnvelopePrefix + Convert.ToBase64String(protectedBytes);
    }

    private static RecoveryManifest? DecodeManifestFromDisk(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return null;

        if (rawText.StartsWith(DpapiEnvelopePrefix, StringComparison.Ordinal))
        {
            var b64 = rawText[DpapiEnvelopePrefix.Length..].Trim();
            var protectedBytes = Convert.FromBase64String(b64);
            var jsonBytes = UnprotectCurrentUser(protectedBytes);
            return JsonSerializer.Deserialize(jsonBytes, RecoveryJsonContext.Default.RecoveryManifest);
        }

        // Graceful backward-compatible fallback for legacy unencrypted JSON manifests
        return JsonSerializer.Deserialize(rawText, RecoveryJsonContext.Default.RecoveryManifest);
    }

    public static string RecoveryRootDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPdf", "Recovery");

    public static void SaveSnapshot(
        RecoveryManifest manifest,
        string sourceBasePdfPath,
        bool forceCopyBasePdf = false,
        string? rootDir = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (string.IsNullOrWhiteSpace(manifest.RecoveryId))
            throw new ArgumentException("RecoveryId must be provided.", nameof(manifest));
        if (string.IsNullOrWhiteSpace(sourceBasePdfPath) || !File.Exists(sourceBasePdfPath))
            return;

        var root = string.IsNullOrWhiteSpace(rootDir) ? RecoveryRootDirectory : rootDir;
        var entryDir = Path.Combine(root, SanitizeId(manifest.RecoveryId));
        Directory.CreateDirectory(entryDir);

        var basePdfName = string.IsNullOrWhiteSpace(manifest.BasePdfFileName) ? BasePdfDefaultName : manifest.BasePdfFileName;
        var basePdfPath = Path.Combine(entryDir, basePdfName);

        // 1. Copy base PDF atomically when needed (first snapshot or after document-level transforms)
        var fullSrc = Path.GetFullPath(sourceBasePdfPath);
        var fullBase = Path.GetFullPath(basePdfPath);
        if (!string.Equals(fullSrc, fullBase, StringComparison.OrdinalIgnoreCase) &&
            (forceCopyBasePdf || !File.Exists(fullBase)))
        {
            var baseTmp = Path.Combine(entryDir, $".base_{Guid.NewGuid():N}.tmp");
            try
            {
                CopyFileSharedRead(fullSrc, baseTmp);
                File.Move(baseTmp, fullBase, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(baseTmp)) File.Delete(baseTmp); } catch { }
                throw;
            }
        }

        // 2. Preserve any volatile/temp referenced assets (e.g. camera captures in DraftCache) inside entry assets/
        PreserveVolatileAssets(manifest, entryDir);

        // 3. Atomically write manifest.json
        manifest.BasePdfFileName = basePdfName;
        manifest.LastUpdatedUtc = DateTimeOffset.UtcNow;
        if (manifest.CreatedUtc == default)
            manifest.CreatedUtc = manifest.LastUpdatedUtc;
        if (manifest.OwnerProcessId == 0)
            manifest.OwnerProcessId = Environment.ProcessId;

        var manifestPath = Path.Combine(entryDir, ManifestFileName);
        var manifestTmp = Path.Combine(entryDir, $".manifest_{Guid.NewGuid():N}.tmp");
        try
        {
            var protectedEnvelope = EncodeManifestForDisk(manifest);
            File.WriteAllText(manifestTmp, protectedEnvelope, Encoding.UTF8);
            File.Move(manifestTmp, manifestPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(manifestTmp)) File.Delete(manifestTmp); } catch { }
            throw;
        }
    }

    public static List<RecoveryEntry> LoadRecoverableEntries(
        IEnumerable<string>? excludeRecoveryIds = null,
        bool ignoreActiveProcessCheck = false,
        string? rootDir = null)
    {
        var results = new List<RecoveryEntry>();
        var root = string.IsNullOrWhiteSpace(rootDir) ? RecoveryRootDirectory : rootDir;
        if (!Directory.Exists(root)) return results;

        var excluded = excludeRecoveryIds is not null
            ? new HashSet<string>(excludeRecoveryIds, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var otherLiveAppPids = ignoreActiveProcessCheck ? null : GetOtherRunningAppProcessIds();

        IEnumerable<string> dirs;
        try
        {
            dirs = Directory.EnumerateDirectories(root);
        }
        catch
        {
            return results;
        }

        foreach (var dir in dirs)
        {
            try
            {
                var manifestPath = Path.Combine(dir, ManifestFileName);
                if (!File.Exists(manifestPath))
                {
                    PruneStaleIncompleteDirectory(dir);
                    continue;
                }

                var rawText = File.ReadAllText(manifestPath, Encoding.UTF8);
                var manifest = DecodeManifestFromDisk(rawText);
                if (manifest is null || string.IsNullOrWhiteSpace(manifest.RecoveryId))
                    continue;

                if (excluded.Contains(manifest.RecoveryId))
                    continue;

                if (otherLiveAppPids is not null &&
                    manifest.OwnerProcessId > 0 &&
                    otherLiveAppPids.Contains(manifest.OwnerProcessId))
                {
                    continue;
                }

                var basePdfName = string.IsNullOrWhiteSpace(manifest.BasePdfFileName)
                    ? BasePdfDefaultName
                    : Path.GetFileName(manifest.BasePdfFileName);
                var basePdfPath = Path.Combine(dir, basePdfName);
                if (!File.Exists(basePdfPath) || new FileInfo(basePdfPath).Length == 0)
                {
                    PruneStaleIncompleteDirectory(dir);
                    continue;
                }

                results.Add(new RecoveryEntry(manifest, dir, basePdfPath));
            }
            catch
            {
                // Skip unreadable or partially written entries
            }
        }

        return results
            .OrderByDescending(e => e.Manifest.LastUpdatedUtc)
            .ToList();
    }

    public static void Delete(string? recoveryId, string? rootDir = null)
    {
        if (string.IsNullOrWhiteSpace(recoveryId)) return;
        try
        {
            var root = string.IsNullOrWhiteSpace(rootDir) ? RecoveryRootDirectory : rootDir;
            var entryDir = Path.Combine(root, SanitizeId(recoveryId));
            if (Directory.Exists(entryDir))
                Directory.Delete(entryDir, recursive: true);
        }
        catch
        {
        }
    }

    public static void DeleteAll(IEnumerable<string> recoveryIds, string? rootDir = null)
    {
        foreach (var id in recoveryIds)
            Delete(id, rootDir);
    }

    private static void PreserveVolatileAssets(RecoveryManifest manifest, string entryDir)
    {
        if (manifest.Annotations.Count == 0) return;

        string? assetsDir = null;
        foreach (var item in manifest.Annotations)
        {
            if (!string.IsNullOrWhiteSpace(item.ImagePath) &&
                File.Exists(item.ImagePath) &&
                IsVolatilePath(item.ImagePath, entryDir))
            {
                assetsDir ??= EnsureAssetsDir(entryDir);
                var ext = Path.GetExtension(item.ImagePath);
                var dest = Path.Combine(assetsDir, $"img_{item.Id}{(string.IsNullOrEmpty(ext) ? ".bin" : ext)}");
                if (!File.Exists(dest))
                    CopyFileSharedRead(item.ImagePath, dest);
                item.ImagePath = dest;
            }

            if (!string.IsNullOrWhiteSpace(item.AttachmentFilePath) &&
                File.Exists(item.AttachmentFilePath) &&
                IsVolatilePath(item.AttachmentFilePath, entryDir))
            {
                assetsDir ??= EnsureAssetsDir(entryDir);
                var safeName = Path.GetFileName(item.AttachmentFilePath);
                var dest = Path.Combine(assetsDir, $"att_{item.Id}_{safeName}");
                if (!File.Exists(dest))
                    CopyFileSharedRead(item.AttachmentFilePath, dest);
                item.AttachmentFilePath = dest;
            }
        }
    }

    private static string EnsureAssetsDir(string entryDir)
    {
        var dir = Path.Combine(entryDir, "assets");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static bool IsVolatilePath(string filePath, string entryDir)
    {
        try
        {
            var full = Path.GetFullPath(filePath);
            var fullEntry = Path.GetFullPath(entryDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.StartsWith(fullEntry, StringComparison.OrdinalIgnoreCase))
                return false;

            var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
                || PdfCreatorService.IsInternalDraftPath(full);
        }
        catch
        {
            return false;
        }
    }

    private static void CopyFileSharedRead(string sourcePath, string destinationPath)
    {
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }

    private static void PruneStaleIncompleteDirectory(string dir)
    {
        try
        {
            var info = new DirectoryInfo(dir);
            if (DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromHours(1))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }

    private static HashSet<int> GetOtherRunningAppProcessIds()
    {
        var pids = new HashSet<int>();
        try
        {
            var currentPid = Environment.ProcessId;
            using var current = Process.GetCurrentProcess();
            var procName = current.ProcessName;
            foreach (var proc in Process.GetProcessesByName(procName))
            {
                try
                {
                    if (proc.Id != currentPid && !proc.HasExited)
                        pids.Add(proc.Id);
                }
                catch
                {
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
        }
        return pids;
    }

    private static string SanitizeId(string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(id.Where(c => !invalid.Contains(c) && c != '.' && c != '/' && c != '\\').ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? Guid.NewGuid().ToString("N") : cleaned;
    }
}
