using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using WinPdf.Core.Services;

namespace WinPdf.App.ViewModels;

public enum AppWorkspaceMode
{
    Read = 0,
    Annotate = 1,
    Edit = 2,
    Convert = 3,
    Organize = 4
}

public enum LeftPaneSection
{
    Thumbnails = 0,
    Outline = 1,
    Bookmarks = 2,
    Annotations = 3
}

public abstract partial class TabItemViewModelBase : ObservableObject, IDisposable
{
    [ObservableProperty]
    public partial string Header { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string IconGlyph { get; set; } = "\uE8A5";

    public virtual void Dispose() { }
}

public sealed partial class HomeTabViewModel : TabItemViewModelBase
{
    public ObservableCollection<RecentFileEntry> RecentFiles { get; } = [];
    public ObservableCollection<RecoveryEntry> RecoverableEntries { get; } = [];

    [ObservableProperty]
    public partial HistoryViewMode HistoryViewMode { get; set; } = AppSettingsStore.Current.HomeHistoryView;

    public HomeTabViewModel()
    {
        Header = "Home";
        IconGlyph = "\uE80F";
        RefreshRecent();
    }

    public void RefreshRecent()
    {
        var loaded = RecentFilesStore.Load();
        if (RecentFiles.Count == loaded.Count)
        {
            var identical = true;
            for (var i = 0; i < loaded.Count; i++)
            {
                if (!RecentFiles[i].Equals(loaded[i]))
                {
                    identical = false;
                    break;
                }
            }
            if (identical) return;
        }

        var common = Math.Min(RecentFiles.Count, loaded.Count);
        for (var i = 0; i < common; i++)
        {
            if (!RecentFiles[i].Equals(loaded[i]))
                RecentFiles[i] = loaded[i];
        }
        for (var i = common; i < loaded.Count; i++)
        {
            RecentFiles.Add(loaded[i]);
        }
        for (var i = RecentFiles.Count - 1; i >= loaded.Count; i--)
        {
            RecentFiles.RemoveAt(i);
        }
    }

    public void RefreshRecoveryEntries(IEnumerable<string>? excludeRecoveryIds = null)
    {
        var loaded = RecoveryStore.LoadRecoverableEntries(excludeRecoveryIds);
        if (RecoverableEntries.Count == loaded.Count)
        {
            var identical = true;
            for (var i = 0; i < loaded.Count; i++)
            {
                if (!RecoveryEntryMatches(RecoverableEntries[i], loaded[i]))
                {
                    identical = false;
                    break;
                }
            }
            if (identical) return;
        }

        var common = Math.Min(RecoverableEntries.Count, loaded.Count);
        for (var i = 0; i < common; i++)
        {
            if (!RecoveryEntryMatches(RecoverableEntries[i], loaded[i]))
                RecoverableEntries[i] = loaded[i];
        }
        for (var i = common; i < loaded.Count; i++)
        {
            RecoverableEntries.Add(loaded[i]);
        }
        for (var i = RecoverableEntries.Count - 1; i >= loaded.Count; i--)
        {
            RecoverableEntries.RemoveAt(i);
        }
    }

    private static bool RecoveryEntryMatches(RecoveryEntry a, RecoveryEntry b) =>
        string.Equals(a.RecoveryId, b.RecoveryId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.DisplayTitle, b.DisplayTitle, StringComparison.Ordinal) &&
        a.IsUnsavedDraft == b.IsUnsavedDraft &&
        a.Manifest.PageCount == b.Manifest.PageCount &&
        a.Manifest.LastUpdatedUtc == b.Manifest.LastUpdatedUtc &&
        string.Equals(a.BasePdfPath, b.BasePdfPath, StringComparison.OrdinalIgnoreCase);

    public void RemoveRecent(string filePath)
    {
        RecentFilesStore.Remove(filePath);
        RefreshRecent();
    }

    public void ClearRecent()
    {
        RecentFilesStore.Clear();
        RefreshRecent();
    }

    partial void OnHistoryViewModeChanged(HistoryViewMode value)
    {
        AppSettingsStore.Current.HomeHistoryView = value;
        AppSettingsStore.Save();
    }
}

public sealed partial class PageThumbnailItem : ObservableObject
{
    public PageThumbnailItem(int pageIndex, double aspectRatio, double initialPaneWidth = 244.0)
    {
        PageIndex = pageIndex;
        PageNumberText = (pageIndex + 1).ToString();
        AspectRatio = aspectRatio > 0.1 ? aspectRatio : 8.5 / 11.0;
        UpdateForPaneWidth(initialPaneWidth);
    }

    public int PageIndex { get; }
    public string PageNumberText { get; }
    public double AspectRatio { get; }

    [ObservableProperty]
    public partial double ThumbnailWidth { get; set; } = 160.0;

    [ObservableProperty]
    public partial double ThumbnailHeight { get; set; } = 206.0;

    public void UpdateForPaneWidth(double paneWidth)
    {
        // Fill pane cleanly with balanced horizontal margins and zero clipping
        var targetW = Math.Clamp(paneWidth - 44.0, 112.0, 440.0);
        var targetH = Math.Clamp(Math.Round(targetW / AspectRatio), 96.0, 560.0);
        if (Math.Abs(ThumbnailWidth - targetW) >= 1.0)
        {
            ThumbnailWidth = Math.Round(targetW);
            ThumbnailHeight = targetH;
        }
    }
}
