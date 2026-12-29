using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace WinPdf.App.Services;

/// <summary>
/// Ensures modal <see cref="ContentDialog"/> instances set an accessible name, focus their primary
/// interactive control on open, and restore keyboard focus to the triggering element on close.
/// </summary>
public static class DialogAccessibilityHelper
{
    public static async Task<ContentDialogResult> ShowWithFocusManagementAsync(
        ContentDialog dialog,
        Control? primaryFocusTarget = null)
    {
        if (string.IsNullOrEmpty(AutomationProperties.GetName(dialog)) && dialog.Title is string title && !string.IsNullOrWhiteSpace(title))
        {
            AutomationProperties.SetName(dialog, title);
        }

        var previouslyFocused = dialog.XamlRoot is not null
            ? FocusManager.GetFocusedElement(dialog.XamlRoot) as Control
            : null;

        void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
        {
            sender.Opened -= OnOpened;
            var target = primaryFocusTarget ?? FindPrimaryInput(sender.Content as DependencyObject);
            if (target is not null)
            {
                target.Focus(FocusState.Programmatic);
                if (target is TextBox tb)
                    tb.SelectAll();
            }
        }

        dialog.Opened += OnOpened;
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            dialog.Opened -= OnOpened;
            if (previouslyFocused is not null && previouslyFocused.IsLoaded && previouslyFocused.IsEnabled)
            {
                previouslyFocused.DispatcherQueue?.TryEnqueue(() =>
                {
                    try { previouslyFocused.Focus(FocusState.Programmatic); } catch { }
                });
            }
        }
    }

    private static Control? FindPrimaryInput(DependencyObject? root)
    {
        if (root is null) return null;
        if (root is TextBox or PasswordBox or NumberBox or ComboBox or AutoSuggestBox)
            return (Control)root;

        if (root is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                var found = FindPrimaryInput(child);
                if (found is not null) return found;
            }
        }
        else if (root is Border border && border.Child is not null)
        {
            return FindPrimaryInput(border.Child);
        }
        else if (root is ScrollViewer sv && sv.Content is DependencyObject svContent)
        {
            return FindPrimaryInput(svContent);
        }

        return null;
    }
}
