using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using WinPdf.App.ViewModels;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;

namespace WinPdf.App.Services;

/// <summary>
/// Action callbacks supplied by <see cref="Views.DocumentTabView"/> when building a context menu.
/// Keeps menu construction pure and reuses every existing document handler cleanly.
/// </summary>
public sealed class DocumentContextMenuActions
{
    public required Action Undo { get; init; }
    public required Action Redo { get; init; }
    public required Action DeleteSelected { get; init; }
    public required Action DuplicateSelected { get; init; }
    public required Action EditSelectedText { get; init; }
    public required Action<uint> SetSelectedColor { get; init; }
    public required Action<double> SetSelectedOpacity { get; init; }
    public required Action<double> SetSelectedFontSize { get; init; }
    public required Action<double> RotateSelectedBy { get; init; }
    public required Action ResetSelectedRotation { get; init; }

    public required Action<AnnotationToolKind> SelectTool { get; init; }
    public required Action<AppWorkspaceMode> SwitchMode { get; init; }

    public required Action RotatePageLeft { get; init; }
    public required Action RotatePageRight { get; init; }
    public required Action Print { get; init; }
    public required Action ResetZoom { get; init; }
    public required Action CopyPageText { get; init; }
    public required Action CopyAllDocumentText { get; init; }
    public bool HasTextSelection { get; init; }
    public Action? CopySelectedText { get; init; }
    public Action? HighlightSelectedText { get; init; }
    public Action? UnderlineSelectedText { get; init; }
    public Action? StrikethroughSelectedText { get; init; }
    public Action? SelectAllPageText { get; init; }
    public Action? ClearTextSelection { get; init; }
    public required Action AddBookmark { get; init; }
    public required Action Search { get; init; }
    public required Action ToggleFullScreen { get; init; }
    public required Action StartSlideshow { get; init; }
    public required Action DocumentProperties { get; init; }

    public required Action MergePdfs { get; init; }
    public required Action SplitPdf { get; init; }
    public required Action CompressPdf { get; init; }
    public required Action InsertBlankPage { get; init; }
    public required Action InsertFromPdf { get; init; }
    public required Action DeleteCurrentPage { get; init; }
    public required Action ExtractPages { get; init; }
    public required Action CropPages { get; init; }
    public required Action ResizePages { get; init; }
    public required Action OcrExtract { get; init; }
    public required Action OcrMakeSearchable { get; init; }

    public required Action AddTextTool { get; init; }
    public required Action AddImageTool { get; init; }
    public required Action AddLinkTool { get; init; }
    public required Action AddSignatureTool { get; init; }
    public required Action AddRedactTool { get; init; }
    public required Action AttachFile { get; init; }

    public required Action ConvertToWord { get; init; }
    public required Action ConvertToExcel { get; init; }
    public required Action ConvertToPowerPoint { get; init; }
    public required Action ConvertToPng { get; init; }
    public required Action ConvertToJpeg { get; init; }
    public required Action ConvertToRtf { get; init; }
    public required Action ConvertToHtml { get; init; }
    public required Action ConvertToXml { get; init; }
    public required Action ConvertToText { get; init; }
}

/// <summary>
/// Builds native WinUI 3 <see cref="Flyout"/> (single unified surface with top quick-action icon bar + menu list)
/// and <see cref="MenuFlyout"/> context menus across every page and mode in WinPDF,
/// with automatic Fluent backdrop and theme synchronization.
/// </summary>
public static class ContextMenuBuilder
{
    private sealed class UnifiedContextMenu
    {
        public Flyout Flyout { get; } = new() { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        public StackPanel PrimaryBar { get; } = new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            Padding = new Thickness(2, 2, 2, 2)
        };
        public StackPanel ItemsPanel { get; } = new() { Spacing = 1 };

        public void AddPrimary(Button btn) => PrimaryBar.Children.Add(btn);
        public void AddItem(UIElement el) => ItemsPanel.Children.Add(el);
        public void InsertItem(int index, UIElement el) => ItemsPanel.Children.Insert(index, el);
        public void AddSeparator() => ItemsPanel.Children.Add(MakeSeparator());
        public void InsertSeparator(int index) => ItemsPanel.Children.Insert(index, MakeSeparator());

        public Flyout Build()
        {
            var root = new StackPanel { MinWidth = 224, Spacing = 0 };
            if (PrimaryBar.Children.Count > 0)
            {
                root.Children.Add(PrimaryBar);
                if (ItemsPanel.Children.Count > 0)
                    root.Children.Add(MakeSeparator());
            }
            root.Children.Add(ItemsPanel);

            var scroll = new ScrollViewer
            {
                Content = root,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = 620
            };
            Flyout.Content = scroll;

            SystemEffectsService.ApplyToFlyout(Flyout);
            if (Flyout.FlyoutPresenterStyle is Style baseStyle)
            {
                var compactStyle = new Style(typeof(FlyoutPresenter)) { BasedOn = baseStyle };
                compactStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4)));
                compactStyle.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 224.0));
                Flyout.FlyoutPresenterStyle = compactStyle;
            }

            return Flyout;
        }
    }

    public static Flyout BuildAnnotationMenu(
        DocumentTabViewModel vm,
        AnnotationItem item,
        DocumentContextMenuActions actions)
    {
        var menu = new UnifiedContextMenu();
        var flyout = menu.Flyout;
        var perms = vm.Permissions;
        var isEditKind = item.Kind is AnnotationToolKind.Redact or AnnotationToolKind.AddText
            or AnnotationToolKind.Image or AnnotationToolKind.Link or AnnotationToolKind.FileAttachment;
        var canMutateItem = isEditKind ? perms.CanModify : perms.CanAnnotateOrFillForms;

        // Primary quick action bar (Edit text / Duplicate / Delete)
        var canEditText = item.Kind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox
            or AnnotationToolKind.Stamp or AnnotationToolKind.StickyNote or AnnotationToolKind.Link;
        if (canEditText)
        {
            menu.AddPrimary(MakeBarButton(flyout, "\uE70F", "Edit text", actions.EditSelectedText, canMutateItem));
        }
        menu.AddPrimary(MakeBarButton(flyout, "\uE8C8", "Duplicate", actions.DuplicateSelected, canMutateItem));
        menu.AddPrimary(MakeBarButton(flyout, "\uE74D", "Delete", actions.DeleteSelected, canMutateItem));

        // Vertical menu
        AddUndoRedoItems(menu, vm, actions);
        menu.AddSeparator();

        if (item.Kind is not (AnnotationToolKind.Image or AnnotationToolKind.Redact))
        {
            var (colorBtn, colorMenu) = MakeSubMenu("Color", "\uE790", canMutateItem);
            (string Name, uint Argb)[] swatches =
            [
                ("Yellow", 0xFFFFD400),
                ("Red", 0xFFD93025),
                ("Blue", 0xFF0078D4),
                ("Green", 0xFF1E7E34),
                ("Orange", 0xFFE67E22),
                ("Black", 0xFF141416)
            ];
            foreach (var (name, argb) in swatches)
            {
                var mi = MakeMenuItem(name, null, () => { flyout.Hide(); actions.SetSelectedColor(argb); }, isEnabled: canMutateItem);
                mi.Icon = new FontIcon
                {
                    Glyph = "\uEA3A",
                    Foreground = new SolidColorBrush(Color.FromArgb(
                        255,
                        (byte)((argb >> 16) & 0xFF),
                        (byte)((argb >> 8) & 0xFF),
                        (byte)(argb & 0xFF)))
                };
                colorMenu.Items.Add(mi);
            }
            menu.AddItem(colorBtn);

            var (opacityBtn, opacityMenu) = MakeSubMenu("Opacity", "\uE793", canMutateItem);
            foreach (var pct in new[] { 100, 80, 60, 40 })
            {
                var val = pct / 100.0;
                opacityMenu.Items.Add(MakeMenuItem($"{pct}%", null, () => { flyout.Hide(); actions.SetSelectedOpacity(val); }, isEnabled: canMutateItem));
            }
            menu.AddItem(opacityBtn);
        }

        if (item.Kind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox or AnnotationToolKind.Link)
        {
            var (fontBtn, fontMenu) = MakeSubMenu("Font size", "\uE8D2", canMutateItem);
            foreach (var sz in new[] { 10.0, 12.0, 14.0, 18.0, 24.0, 32.0, 48.0, 72.0, 96.0 })
            {
                fontMenu.Items.Add(MakeMenuItem($"{sz:0} pt", null, () => { flyout.Hide(); actions.SetSelectedFontSize(sz); }, isEnabled: canMutateItem));
            }
            menu.AddItem(fontBtn);
        }

        if (AnnotationRotationMath.IsRotatableKind(item.Kind))
        {
            var (rotBtn, rotMenu) = MakeSubMenu("Rotate", "\uE7AD", canMutateItem);
            rotMenu.Items.Add(MakeMenuItem("Rotate left 90°", null, () => { flyout.Hide(); actions.RotateSelectedBy(-90); }, isEnabled: canMutateItem));
            rotMenu.Items.Add(MakeMenuItem("Rotate right 90°", null, () => { flyout.Hide(); actions.RotateSelectedBy(90); }, isEnabled: canMutateItem));
            rotMenu.Items.Add(MakeMenuItem("Reset rotation (0°)", null, () => { flyout.Hide(); actions.ResetSelectedRotation(); }, isEnabled: canMutateItem));
            menu.AddItem(rotBtn);
        }

        menu.AddSeparator();
        menu.AddItem(MakeBarItem(flyout, "\uE72D", "Properties", () => actions.SwitchMode(AppWorkspaceMode.Edit)));
        return menu.Build();
    }

    public static Flyout BuildDocumentPageMenu(
        DocumentTabViewModel vm,
        int pageIndex,
        DocumentContextMenuActions actions)
    {
        var menu = vm.ActiveMode switch
        {
            AppWorkspaceMode.Annotate => BuildAnnotateModeMenu(vm, actions),
            AppWorkspaceMode.Edit => BuildEditModeMenu(vm, pageIndex, actions),
            AppWorkspaceMode.Convert => BuildConvertModeMenu(vm, actions),
            _ => BuildReadModeMenu(vm, pageIndex, actions)
        };

        if (actions.HasTextSelection)
        {
            var perms = vm.Permissions;
            var flyout = menu.Flyout;
            var insertIdx = 0;
            if (actions.CopySelectedText is { } copySel)
                menu.InsertItem(insertIdx++, MakeBarItem(flyout, "\uE8C8", "Copy", copySel, "Ctrl+C", perms.CanCopyOrExtract));
            if (actions.HighlightSelectedText is { } hlSel)
                menu.InsertItem(insertIdx++, MakeBarItem(flyout, "\uE7E6", "Highlight selection", hlSel, isEnabled: perms.CanAnnotateOrFillForms));
            if (actions.UnderlineSelectedText is { } ulSel)
                menu.InsertItem(insertIdx++, MakeBarItem(flyout, "\uE8DC", "Underline selection", ulSel, isEnabled: perms.CanAnnotateOrFillForms));
            if (actions.StrikethroughSelectedText is { } stSel)
                menu.InsertItem(insertIdx++, MakeBarItem(flyout, "\uEDE0", "Strikethrough selection", stSel, isEnabled: perms.CanAnnotateOrFillForms));
            if (insertIdx > 0)
                menu.InsertSeparator(insertIdx);
        }

        return menu.Build();
    }

    public static MenuFlyout BuildTextSelectionMenu(
        DocumentContextMenuActions actions,
        PdfDocumentPermissions? permissions = null)
    {
        var perms = permissions ?? PdfDocumentPermissions.All;
        var flyout = new MenuFlyout
        {
            Placement = FlyoutPlacementMode.Top
        };

        if (actions.CopySelectedText is { } copyItem)
            flyout.Items.Add(MakeMenuItem("Copy text", "\uE8C8", copyItem, "Ctrl+C", perms.CanCopyOrExtract));
        if (actions.HighlightSelectedText is { } hlItem)
            flyout.Items.Add(MakeMenuItem("Highlight selection", "\uE7E6", hlItem, isEnabled: perms.CanAnnotateOrFillForms));
        if (actions.UnderlineSelectedText is { } ulItem)
            flyout.Items.Add(MakeMenuItem("Underline selection", "\uE8DC", ulItem, isEnabled: perms.CanAnnotateOrFillForms));
        if (actions.StrikethroughSelectedText is { } stItem)
            flyout.Items.Add(MakeMenuItem("Strikethrough selection", "\uEDE0", stItem, isEnabled: perms.CanAnnotateOrFillForms));

        if (actions.SelectAllPageText is not null || actions.ClearTextSelection is not null)
            flyout.Items.Add(new MenuFlyoutSeparator());
        if (actions.SelectAllPageText is { } selAll)
            flyout.Items.Add(MakeMenuItem("Select all on page", "\uE8B3", selAll, "Ctrl+A"));
        if (actions.ClearTextSelection is { } clearSel)
            flyout.Items.Add(MakeMenuItem("Clear selection", "\uE894", clearSel, "Esc"));

        SystemEffectsService.ApplyToFlyout(flyout);
        return flyout;
    }

    private static UnifiedContextMenu BuildReadModeMenu(
        DocumentTabViewModel vm,
        int pageIndex,
        DocumentContextMenuActions actions)
    {
        var menu = new UnifiedContextMenu();
        var flyout = menu.Flyout;
        var perms = vm.Permissions;

        // Compact quick action top bar
        var delBtn = MakeBarButton(flyout, "\uE74D", "Delete selected annotation", actions.DeleteSelected,
            vm.SelectedAnnotation is not null && (perms.CanModify || perms.CanAnnotateOrFillForms));
        menu.AddPrimary(delBtn);
        menu.AddPrimary(MakeRotateLeftBarButton(flyout, actions.RotatePageLeft, perms.CanAssemble));
        menu.AddPrimary(MakeBarButton(flyout, "\uE7AD", "Rotate right 90°", actions.RotatePageRight, perms.CanAssemble));
        menu.AddPrimary(MakeBarButton(flyout, "\uE749", "Print", actions.Print, perms.CanPrint));

        // Vertical menu
        menu.AddItem(MakeBarItem(flyout, "\uE721", "Find in document", actions.Search, "Ctrl+F"));
        menu.AddItem(MakeBarItem(flyout, "\uE8A3", "Reset zoom", actions.ResetZoom, "Ctrl+0"));
        menu.AddItem(MakeBarItem(flyout, "\uE8C8", $"Copy page {pageIndex + 1} text", actions.CopyPageText, isEnabled: perms.CanCopyOrExtract));
        menu.AddItem(MakeBarItem(flyout, "\uE8B3", "Copy all text", actions.CopyAllDocumentText, isEnabled: perms.CanCopyOrExtract));
        menu.AddItem(MakeBarItem(flyout, "\uE8A4", "Add bookmark", actions.AddBookmark, "Ctrl+B"));
        menu.AddSeparator();

        menu.AddItem(MakeBarItem(flyout, "\uE786", "Slideshow", actions.StartSlideshow, "F5"));
        menu.AddItem(MakeBarItem(flyout, "\uE740", "Full screen", actions.ToggleFullScreen, "F11"));
        menu.AddSeparator();

        menu.AddItem(MakeBarItem(flyout, "\uE70F", "Switch to Annotate", () => actions.SwitchMode(AppWorkspaceMode.Annotate)));
        menu.AddItem(MakeBarItem(flyout, "\uE8D2", "Switch to Edit", () => actions.SwitchMode(AppWorkspaceMode.Edit)));
        menu.AddItem(MakeBarItem(flyout, "\uE80A", "Switch to Organize", () => actions.SwitchMode(AppWorkspaceMode.Organize)));
        menu.AddItem(MakeConvertSubMenu(flyout, perms, actions));

        if (vm.CanUndoAny || vm.CanRedoAny)
        {
            menu.AddSeparator();
            AddUndoRedoItems(menu, vm, actions);
        }

        menu.AddSeparator();
        menu.AddItem(MakeBarItem(flyout, "\uE946", "Document properties", actions.DocumentProperties, "Ctrl+D"));
        return menu;
    }

    private static UnifiedContextMenu BuildAnnotateModeMenu(
        DocumentTabViewModel vm,
        DocumentContextMenuActions actions)
    {
        var menu = new UnifiedContextMenu();
        var flyout = menu.Flyout;
        var perms = vm.Permissions;

        // Primary quick tool bar: 6 core markup/draw icons
        menu.AddPrimary(MakeBarButton(flyout, "\uE8B0", "Select / Move", () => actions.SelectTool(AnnotationToolKind.None)));
        menu.AddPrimary(MakeBarButton(flyout, "\uE7E6", "Highlight", () => actions.SelectTool(AnnotationToolKind.Highlight), perms.CanAnnotateOrFillForms));
        menu.AddPrimary(MakeBarButton(flyout, "\uE8DC", "Underline", () => actions.SelectTool(AnnotationToolKind.Underline), perms.CanAnnotateOrFillForms));
        menu.AddPrimary(MakeBarButton(flyout, "\uEDE0", "Strikethrough", () => actions.SelectTool(AnnotationToolKind.Strikethrough), perms.CanAnnotateOrFillForms));
        menu.AddPrimary(MakeBarButton(flyout, "\uEE56", "Ink / Pen", () => actions.SelectTool(AnnotationToolKind.Ink), perms.CanAnnotateOrFillForms));
        menu.AddPrimary(MakeBarButton(flyout, "\uE75C", "Eraser", () => actions.SelectTool(AnnotationToolKind.Eraser), perms.CanAnnotateOrFillForms));

        // Remaining annotation tools
        menu.AddItem(MakeBarItem(flyout, "\uE8D2", "Text box", () => actions.SelectTool(AnnotationToolKind.TextBox), isEnabled: perms.CanAnnotateOrFillForms));
        menu.AddItem(MakeBarItem(flyout, "\uE90A", "Sticky note", () => actions.SelectTool(AnnotationToolKind.StickyNote), isEnabled: perms.CanAnnotateOrFillForms));

        var (shapesBtn, shapesMenu) = MakeSubMenu("Shapes", "\uF158", perms.CanAnnotateOrFillForms);
        shapesMenu.Items.Add(MakeMenuItem("Rectangle", "\uF158", () => { flyout.Hide(); actions.SelectTool(AnnotationToolKind.Rectangle); }, isEnabled: perms.CanAnnotateOrFillForms));
        shapesMenu.Items.Add(MakeMenuItem("Oval", "\uEA3A", () => { flyout.Hide(); actions.SelectTool(AnnotationToolKind.Ellipse); }, isEnabled: perms.CanAnnotateOrFillForms));
        shapesMenu.Items.Add(MakeMenuItem("Arrow", "\uE72A", () => { flyout.Hide(); actions.SelectTool(AnnotationToolKind.Arrow); }, isEnabled: perms.CanAnnotateOrFillForms));
        shapesMenu.Items.Add(MakeMenuItem("Line", "\uE94E", () => { flyout.Hide(); actions.SelectTool(AnnotationToolKind.Line); }, isEnabled: perms.CanAnnotateOrFillForms));
        menu.AddItem(shapesBtn);

        menu.AddItem(MakeBarItem(flyout, "\uE7C1", "Stamp", () => actions.SelectTool(AnnotationToolKind.Stamp), isEnabled: perms.CanAnnotateOrFillForms));
        menu.AddSeparator();

        AddUndoRedoItems(menu, vm, actions);
        menu.AddSeparator();
        menu.AddItem(MakeBarItem(flyout, "\uE8A3", "Reset zoom", actions.ResetZoom, "Ctrl+0"));
        menu.AddItem(MakeBarItem(flyout, "\uE8C8", "Copy page text", actions.CopyPageText, isEnabled: perms.CanCopyOrExtract));
        menu.AddItem(MakeBarItem(flyout, "\uE8B3", "Copy all text", actions.CopyAllDocumentText, isEnabled: perms.CanCopyOrExtract));
        menu.AddItem(MakeBarItem(flyout, "\uE8A4", "Add bookmark", actions.AddBookmark, "Ctrl+B"));
        menu.AddSeparator();
        menu.AddItem(MakeBarItem(flyout, "\uE7AD", "Rotate right 90°", actions.RotatePageRight, isEnabled: perms.CanAssemble));
        menu.AddItem(MakeBarItem(flyout, "\uE749", "Print", actions.Print, "Ctrl+P", perms.CanPrint));
        menu.AddItem(MakeBarItem(flyout, "\uE946", "Document properties", actions.DocumentProperties, "Ctrl+D"));
        return menu;
    }

    private static UnifiedContextMenu BuildEditModeMenu(
        DocumentTabViewModel vm,
        int pageIndex,
        DocumentContextMenuActions actions)
    {
        var menu = new UnifiedContextMenu();
        var flyout = menu.Flyout;
        var perms = vm.Permissions;

        // Top bar: Delete / Rotate Left / Rotate Right / Print
        var delBtn = MakeBarButton(flyout, "\uE74D", "Delete selected annotation", actions.DeleteSelected,
            vm.SelectedAnnotation is not null && (perms.CanModify || perms.CanAnnotateOrFillForms));
        menu.AddPrimary(delBtn);
        menu.AddPrimary(MakeRotateLeftBarButton(flyout, actions.RotatePageLeft, perms.CanAssemble));
        menu.AddPrimary(MakeBarButton(flyout, "\uE7AD", "Rotate right 90°", actions.RotatePageRight, perms.CanAssemble));
        menu.AddPrimary(MakeBarButton(flyout, "\uE749", "Print", actions.Print, perms.CanPrint));

        // Edit / Organize / Convert vertical list
        menu.AddItem(MakeBarItem(flyout, "\uE8D2", "Edit text", actions.AddTextTool, isEnabled: perms.CanModify));
        menu.AddItem(MakeBarItem(flyout, "\uE8A4", "Add bookmark", actions.AddBookmark, "Ctrl+B"));
        menu.AddItem(MakeMergeSplitSubMenu(flyout, perms, actions));
        menu.AddItem(MakeBarItem(flyout, "\uE7B8", "Compress PDF", actions.CompressPdf, isEnabled: perms.CanModify));
        menu.AddSeparator();

        var (insertBtn, insertMenu) = MakeSubMenu("Insert pages", "\uE710", perms.CanAssemble);
        insertMenu.Items.Add(MakeMenuItem("Blank page...", "\uE8A5", () => { flyout.Hide(); actions.InsertBlankPage(); }, isEnabled: perms.CanAssemble));
        insertMenu.Items.Add(MakeMenuItem("From PDF...", "\uE8E5", () => { flyout.Hide(); actions.InsertFromPdf(); }, isEnabled: perms.CanAssemble));
        menu.AddItem(insertBtn);

        menu.AddItem(MakeBarItem(flyout, "\uE74D", $"Delete page {pageIndex + 1}", actions.DeleteCurrentPage, "Ctrl+Shift+D", perms.CanAssemble));
        menu.AddItem(MakeBarItem(flyout, "\uE8A7", "Extract pages...", actions.ExtractPages, "Ctrl+Shift+E", perms.CanCopyOrExtract));
        menu.AddItem(MakeBarItem(flyout, "\uE7A8", "Crop pages...", actions.CropPages, "Ctrl+Shift+C", perms.CanModify));
        menu.AddItem(MakeBarItem(flyout, "\uE744", "Page resize...", actions.ResizePages, "Ctrl+Shift+R", perms.CanModify));
        menu.AddItem(MakeBarItem(flyout, "\uE8F1", "OCR pages...", actions.OcrMakeSearchable, "Ctrl+Shift+O", perms.CanModify));
        menu.AddSeparator();

        var (addBtn, addMenu) = MakeSubMenu("Add...", "\uE710", perms.CanModify || perms.CanAnnotateOrFillForms);
        addMenu.Items.Add(MakeMenuItem("Text", "\uE8D2", () => { flyout.Hide(); actions.AddTextTool(); }, isEnabled: perms.CanModify));
        addMenu.Items.Add(MakeMenuItem("Image...", "\uEB9F", () => { flyout.Hide(); actions.AddImageTool(); }, isEnabled: perms.CanModify));
        addMenu.Items.Add(MakeMenuItem("Link", "\uE71B", () => { flyout.Hide(); actions.AddLinkTool(); }, isEnabled: perms.CanModify));
        addMenu.Items.Add(MakeMenuItem("Signature...", "\uE929", () => { flyout.Hide(); actions.AddSignatureTool(); }, isEnabled: perms.CanAnnotateOrFillForms));
        addMenu.Items.Add(MakeMenuItem("Redaction", "\uE730", () => { flyout.Hide(); actions.AddRedactTool(); }, isEnabled: perms.CanModify));
        addMenu.Items.Add(MakeMenuItem("Attachment...", "\uE723", () => { flyout.Hide(); actions.AttachFile(); }, isEnabled: perms.CanModify));
        menu.AddItem(addBtn);

        menu.AddItem(MakeConvertSubMenu(flyout, perms, actions));

        if (vm.CanUndoAny || vm.CanRedoAny)
        {
            menu.AddSeparator();
            AddUndoRedoItems(menu, vm, actions);
        }

        menu.AddSeparator();
        menu.AddItem(MakeBarItem(flyout, "\uE946", "Document properties", actions.DocumentProperties, "Ctrl+D"));
        return menu;
    }

    private static UnifiedContextMenu BuildConvertModeMenu(
        DocumentTabViewModel vm,
        DocumentContextMenuActions actions)
    {
        var menu = new UnifiedContextMenu();
        var flyout = menu.Flyout;
        var perms = vm.Permissions;

        menu.AddPrimary(MakeRotateLeftBarButton(flyout, actions.RotatePageLeft, perms.CanAssemble));
        menu.AddPrimary(MakeBarButton(flyout, "\uE7AD", "Rotate right 90°", actions.RotatePageRight, perms.CanAssemble));
        menu.AddPrimary(MakeBarButton(flyout, "\uE749", "Print", actions.Print, perms.CanPrint));

        menu.AddItem(MakeBarItem(flyout, "\uE8A5", "Export to Word (.docx)", actions.ConvertToWord, isEnabled: perms.CanCopyOrExtract));
        menu.AddItem(MakeBarItem(flyout, "\uE80A", "Export to Excel (.xlsx)", actions.ConvertToExcel, isEnabled: perms.CanCopyOrExtract));
        menu.AddItem(MakeBarItem(flyout, "\uE786", "Export to PowerPoint (.pptx)", actions.ConvertToPowerPoint, isEnabled: perms.CanCopyOrExtract));
        menu.AddItem(MakeBarItem(flyout, "\uEB9F", "Export to PNG images", actions.ConvertToPng, isEnabled: perms.CanCopyOrExtract));
        menu.AddItem(MakeBarItem(flyout, "\uEB9F", "Export to JPEG images", actions.ConvertToJpeg, isEnabled: perms.CanCopyOrExtract));
        menu.AddSeparator();
        menu.AddItem(MakeBarItem(flyout, "\uE8F1", "Extract text with OCR", actions.OcrExtract, isEnabled: perms.CanCopyOrExtract));
        menu.AddItem(MakeBarItem(flyout, "\uE721", "Make PDF searchable (OCR)", actions.OcrMakeSearchable, "Ctrl+Shift+O", perms.CanModify));
        menu.AddSeparator();
        menu.AddItem(MakeBarItem(flyout, "\uE8A3", "Reset zoom", actions.ResetZoom, "Ctrl+0"));
        AddUndoRedoItems(menu, vm, actions);
        menu.AddSeparator();
        menu.AddItem(MakeBarItem(flyout, "\uE946", "Document properties", actions.DocumentProperties, "Ctrl+D"));
        return menu;
    }

    public static Flyout BuildOrganizeCardMenu(
        DocumentTabViewModel vm,
        Action openInRead,
        Action rotateLeft,
        Action rotateRight,
        Action duplicate,
        Action delete,
        Action insertBefore,
        Action insertAfter,
        Action insertPdf,
        Action extractSelected,
        Action cropPages,
        Action resizePages,
        Action compressPdf,
        Action selectAll,
        Action clearSelection,
        Action undo,
        Action redo,
        Action print)
    {
        var menu = new UnifiedContextMenu();
        var flyout = menu.Flyout;
        var perms = vm.Permissions;

        menu.AddPrimary(MakeBarButton(flyout, "\uE74D", "Delete", delete, perms.CanAssemble));
        menu.AddPrimary(MakeRotateLeftBarButton(flyout, rotateLeft, perms.CanAssemble));
        menu.AddPrimary(MakeBarButton(flyout, "\uE7AD", "Rotate right 90°", rotateRight, perms.CanAssemble));
        menu.AddPrimary(MakeBarButton(flyout, "\uE8C8", "Duplicate", duplicate, perms.CanAssemble));

        menu.AddItem(MakeBarItem(flyout, "\uE8A5", "Open in Read mode", openInRead));
        menu.AddSeparator();
        menu.AddItem(MakeBarItem(flyout, "\uE710", "Insert blank page before", insertBefore, isEnabled: perms.CanAssemble));
        menu.AddItem(MakeBarItem(flyout, "\uE710", "Insert blank page after", insertAfter, isEnabled: perms.CanAssemble));
        menu.AddItem(MakeBarItem(flyout, "\uE8E5", "Insert from PDF...", insertPdf, isEnabled: perms.CanAssemble));
        menu.AddItem(MakeBarItem(flyout, "\uE8A7", "Extract selected...", extractSelected, "Ctrl+Shift+E", perms.CanCopyOrExtract));
        menu.AddItem(MakeBarItem(flyout, "\uE7A8", "Crop pages...", cropPages, "Ctrl+Shift+C", perms.CanModify));
        menu.AddItem(MakeBarItem(flyout, "\uE744", "Page resize...", resizePages, "Ctrl+Shift+R", perms.CanModify));
        menu.AddItem(MakeBarItem(flyout, "\uE7B8", "Compress PDF", compressPdf, isEnabled: perms.CanModify));
        menu.AddSeparator();
        menu.AddItem(MakeBarItem(flyout, "\uE8B3", "Select all", selectAll, "Ctrl+A"));
        menu.AddItem(MakeBarItem(flyout, "\uE8E6", "Clear selection", clearSelection));
        menu.AddSeparator();

        menu.AddItem(MakeBarItem(flyout, "\uE7A7", "Undo", undo, "Ctrl+Z", vm.CanUndoAny));
        menu.AddItem(MakeBarItem(flyout, "\uE7A6", "Redo", redo, "Ctrl+Y", vm.CanRedoAny));

        menu.AddSeparator();
        menu.AddItem(MakeBarItem(flyout, "\uE749", "Print", print, "Ctrl+P", perms.CanPrint));

        return menu.Build();
    }

    public static MenuFlyout BuildOrganizeBackgroundMenu(
        DocumentTabViewModel vm,
        Action insertBlank,
        Action insertPdf,
        Action mergeSplit,
        Action selectAll,
        Action clearSelection,
        Action undo,
        Action redo)
    {
        var mf = new MenuFlyout();
        var perms = vm.Permissions;
        mf.Items.Add(MakeMenuItem("Insert blank page...", "\uE710", insertBlank, isEnabled: perms.CanAssemble));
        mf.Items.Add(MakeMenuItem("Insert from PDF...", "\uE8E5", insertPdf, isEnabled: perms.CanAssemble));
        mf.Items.Add(MakeMenuItem("Merge PDFs...", "\uE8AB", mergeSplit, isEnabled: perms.CanAssemble));
        mf.Items.Add(new MenuFlyoutSeparator());
        mf.Items.Add(MakeMenuItem("Select all", "\uE8B3", selectAll, "Ctrl+A"));
        mf.Items.Add(MakeMenuItem("Clear selection", "\uE8E6", clearSelection));
        mf.Items.Add(new MenuFlyoutSeparator());

        mf.Items.Add(MakeMenuItem("Undo", "\uE7A7", undo, "Ctrl+Z", vm.CanUndoAny));
        mf.Items.Add(MakeMenuItem("Redo", "\uE7A6", redo, "Ctrl+Y", vm.CanRedoAny));

        SystemEffectsService.ApplyToFlyout(mf);
        return mf;
    }

    public static MenuFlyout BuildTabHeaderMenu(
        bool canCloseOthers,
        bool canCloseRight,
        bool hasSavedFile,
        Action close,
        Action closeOthers,
        Action closeRight,
        Action openInNewWindow,
        Action showInExplorer,
        Action copyPath)
    {
        var mf = new MenuFlyout();
        mf.Items.Add(MakeMenuItem("Close", "\uE8BB", close, "Ctrl+W"));

        var others = MakeMenuItem("Close other tabs", null, closeOthers);
        others.IsEnabled = canCloseOthers;
        mf.Items.Add(others);

        var right = MakeMenuItem("Close tabs to the right", null, closeRight);
        right.IsEnabled = canCloseRight;
        mf.Items.Add(right);

        mf.Items.Add(new MenuFlyoutSeparator());
        mf.Items.Add(MakeMenuItem("Move to new window", "\uE8A7", openInNewWindow));

        var reveal = MakeMenuItem("Show in File Explorer", "\uE838", showInExplorer);
        reveal.IsEnabled = hasSavedFile;
        mf.Items.Add(reveal);

        var copy = MakeMenuItem("Copy file path", "\uE8C8", copyPath);
        copy.IsEnabled = hasSavedFile;
        mf.Items.Add(copy);

        SystemEffectsService.ApplyToFlyout(mf);
        return mf;
    }

    public static MenuFlyout BuildHomeBackgroundMenu(
        Action openPdf,
        Action createPdf,
        Action openBatch,
        Action clearRecent,
        Action openSettings)
    {
        var mf = new MenuFlyout();
        mf.Items.Add(MakeMenuItem("Open PDF...", "\uE8E5", openPdf, "Ctrl+O"));
        mf.Items.Add(MakeMenuItem("Create PDF...", "\uE8A5", createPdf, "Ctrl+N"));
        mf.Items.Add(MakeMenuItem("Batch Tools", "\uE8AB", openBatch));
        mf.Items.Add(new MenuFlyoutSeparator());
        mf.Items.Add(MakeMenuItem("Clear recent history", "\uE74D", clearRecent));
        mf.Items.Add(MakeMenuItem("Settings", "\uE713", openSettings, "Ctrl+,"));
        SystemEffectsService.ApplyToFlyout(mf);
        return mf;
    }

    public static MenuFlyout BuildRecentFileMenu(
        Action open,
        Action openInNewWindow,
        Action showInExplorer,
        Action copyPath,
        Action remove)
    {
        var mf = new MenuFlyout();
        mf.Items.Add(MakeMenuItem("Open", "\uE8E5", open));
        mf.Items.Add(MakeMenuItem("Open in new window", "\uE8A7", openInNewWindow));
        mf.Items.Add(MakeMenuItem("Show in File Explorer", "\uE838", showInExplorer));
        mf.Items.Add(MakeMenuItem("Copy file path", "\uE8C8", copyPath));
        mf.Items.Add(new MenuFlyoutSeparator());
        mf.Items.Add(MakeMenuItem("Remove from recent", "\uE74D", remove));
        SystemEffectsService.ApplyToFlyout(mf);
        return mf;
    }

    public static MenuFlyout BuildRecoveryItemMenu(Action recover, Action discard)
    {
        var mf = new MenuFlyout();
        mf.Items.Add(MakeMenuItem("Recover", "\uE777", recover));
        mf.Items.Add(MakeMenuItem("Discard", "\uE74D", discard));
        SystemEffectsService.ApplyToFlyout(mf);
        return mf;
    }

    public static MenuFlyout BuildBatchBackgroundMenu(Action addFiles, Action clearQueue, Action backToHome)
    {
        var mf = new MenuFlyout();
        mf.Items.Add(MakeMenuItem("Add files...", "\uE710", addFiles));
        mf.Items.Add(MakeMenuItem("Clear queue", "\uE74D", clearQueue));
        mf.Items.Add(new MenuFlyoutSeparator());
        mf.Items.Add(MakeMenuItem("Back to Home", "\uE80F", backToHome));
        SystemEffectsService.ApplyToFlyout(mf);
        return mf;
    }

    public static MenuFlyout BuildSettingsMenu(Action openSettingsFolder, Action resetDefaults)
    {
        var mf = new MenuFlyout();
        mf.Items.Add(MakeMenuItem("Open settings folder", "\uE838", openSettingsFolder));
        mf.Items.Add(new MenuFlyoutSeparator());
        mf.Items.Add(MakeMenuItem("Reset settings to defaults", "\uE777", resetDefaults));
        SystemEffectsService.ApplyToFlyout(mf);
        return mf;
    }

    private static void AddUndoRedoItems(
        UnifiedContextMenu menu,
        DocumentTabViewModel vm,
        DocumentContextMenuActions actions)
    {
        var undoText = vm.NextUndoLabel is string ul ? $"Undo {ul}" : "Undo";
        var redoText = vm.NextRedoLabel is string rl ? $"Redo {rl}" : "Redo";

        menu.AddItem(MakeBarItem(menu.Flyout, "\uE7A7", undoText, actions.Undo, "Ctrl+Z", vm.CanUndoAny));
        menu.AddItem(MakeBarItem(menu.Flyout, "\uE7A6", redoText, actions.Redo, "Ctrl+Y", vm.CanRedoAny));
    }

    private static Button MakeMergeSplitSubMenu(
        Flyout ownerFlyout,
        PdfDocumentPermissions perms,
        DocumentContextMenuActions actions)
    {
        var (btn, sub) = MakeSubMenu("Merge and split", "\uE8AB", perms.CanAssemble || perms.CanCopyOrExtract);
        sub.Items.Add(MakeMenuItem("Merge PDFs...", "\uE8AB", () => { ownerFlyout.Hide(); actions.MergePdfs(); }, isEnabled: perms.CanAssemble));
        sub.Items.Add(MakeMenuItem("Split PDF...", "\uE8B7", () => { ownerFlyout.Hide(); actions.SplitPdf(); }, isEnabled: perms.CanCopyOrExtract));
        return btn;
    }

    private static Button MakeConvertSubMenu(
        Flyout ownerFlyout,
        PdfDocumentPermissions perms,
        DocumentContextMenuActions actions)
    {
        var (btn, sub) = MakeSubMenu("Convert to", "\uE8AB", perms.CanCopyOrExtract || perms.CanModify);
        sub.Items.Add(MakeMenuItem("Word (.docx)", "\uE8A5", () => { ownerFlyout.Hide(); actions.ConvertToWord(); }, isEnabled: perms.CanCopyOrExtract));
        sub.Items.Add(MakeMenuItem("Excel (.xlsx)", "\uE80A", () => { ownerFlyout.Hide(); actions.ConvertToExcel(); }, isEnabled: perms.CanCopyOrExtract));
        sub.Items.Add(MakeMenuItem("PowerPoint (.pptx)", "\uE786", () => { ownerFlyout.Hide(); actions.ConvertToPowerPoint(); }, isEnabled: perms.CanCopyOrExtract));
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeMenuItem("PNG images", "\uEB9F", () => { ownerFlyout.Hide(); actions.ConvertToPng(); }, isEnabled: perms.CanCopyOrExtract));
        sub.Items.Add(MakeMenuItem("JPEG images", "\uEB9F", () => { ownerFlyout.Hide(); actions.ConvertToJpeg(); }, isEnabled: perms.CanCopyOrExtract));
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeMenuItem("RTF", "\uE8A5", () => { ownerFlyout.Hide(); actions.ConvertToRtf(); }, isEnabled: perms.CanCopyOrExtract));
        sub.Items.Add(MakeMenuItem("HTML", "\uE774", () => { ownerFlyout.Hide(); actions.ConvertToHtml(); }, isEnabled: perms.CanCopyOrExtract));
        sub.Items.Add(MakeMenuItem("XML", "\uE943", () => { ownerFlyout.Hide(); actions.ConvertToXml(); }, isEnabled: perms.CanCopyOrExtract));
        sub.Items.Add(MakeMenuItem("Plain text (.txt)", "\uE8A5", () => { ownerFlyout.Hide(); actions.ConvertToText(); }, isEnabled: perms.CanCopyOrExtract));
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeMenuItem("OCR extract text...", "\uE8F1", () => { ownerFlyout.Hide(); actions.OcrExtract(); }, isEnabled: perms.CanCopyOrExtract));
        sub.Items.Add(MakeMenuItem("Make searchable (OCR)...", "\uE721", () => { ownerFlyout.Hide(); actions.OcrMakeSearchable(); }, isEnabled: perms.CanModify));
        return btn;
    }

    private static Style? GetSubtleButtonStyle() =>
        Application.Current?.Resources.TryGetValue("SubtleButtonStyle", out var obj) == true ? obj as Style : null;

    private static Border MakeSeparator()
    {
        Brush? brush = Application.Current?.Resources.TryGetValue("DividerStrokeColorDefaultBrush", out var b) == true
            ? b as Brush
            : new SolidColorBrush(Color.FromArgb(40, 128, 128, 128));
        return new Border
        {
            Height = 1,
            Margin = new Thickness(8, 4, 8, 4),
            Background = brush
        };
    }

    private static (Button Button, MenuFlyout Menu) MakeSubMenu(string label, string glyph, bool isEnabled = true)
    {
        var sub = new MenuFlyout { Placement = FlyoutPlacementMode.RightEdgeAlignedTop };
        SystemEffectsService.ApplyToFlyout(sub);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon { Glyph = glyph, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var chevron = new FontIcon
        {
            Glyph = "\uE76C",
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 0, 0),
            Opacity = 0.7
        };
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(text, 1);
        Grid.SetColumn(chevron, 2);
        grid.Children.Add(icon);
        grid.Children.Add(text);
        grid.Children.Add(chevron);

        var btn = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = 32,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(4),
            Style = GetSubtleButtonStyle(),
            Flyout = sub,
            IsEnabled = isEnabled,
            Opacity = isEnabled ? 1.0 : 0.42
        };
        return (btn, sub);
    }

    private static Button MakeBarButton(Flyout ownerFlyout, string glyph, string tooltip, Action onClick, bool isEnabled = true)
    {
        var btn = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 15 },
            Width = 38,
            Height = 34,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = GetSubtleButtonStyle(),
            IsEnabled = isEnabled,
            Opacity = isEnabled ? 1.0 : 0.42
        };
        ToolTipService.SetToolTip(btn, tooltip);
        btn.Click += (_, _) =>
        {
            ownerFlyout.Hide();
            onClick();
        };
        return btn;
    }

    private static Button MakeRotateLeftBarButton(Flyout ownerFlyout, Action onClick, bool isEnabled = true)
    {
        var icon = new FontIcon
        {
            Glyph = "\uE7AD",
            FontSize = 15,
            RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
            RenderTransform = new ScaleTransform { ScaleX = -1 }
        };
        var btn = new Button
        {
            Content = icon,
            Width = 38,
            Height = 34,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = GetSubtleButtonStyle(),
            IsEnabled = isEnabled,
            Opacity = isEnabled ? 1.0 : 0.42
        };
        ToolTipService.SetToolTip(btn, "Rotate left 90°");
        btn.Click += (_, _) =>
        {
            ownerFlyout.Hide();
            onClick();
        };
        return btn;
    }

    private static Button MakeBarItem(Flyout ownerFlyout, string glyph, string label, Action onClick, string? shortcut = null, bool isEnabled = true)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon { Glyph = glyph, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(icon);
        grid.Children.Add(text);

        if (!string.IsNullOrEmpty(shortcut))
        {
            var accel = new TextBlock
            {
                Text = shortcut,
                FontSize = 11.5,
                Opacity = 0.62,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(18, 0, 0, 0)
            };
            Grid.SetColumn(accel, 2);
            grid.Children.Add(accel);
        }

        var btn = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = 32,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(4),
            Style = GetSubtleButtonStyle(),
            IsEnabled = isEnabled,
            Opacity = isEnabled ? 1.0 : 0.42
        };
        btn.Click += (_, _) =>
        {
            ownerFlyout.Hide();
            onClick();
        };
        return btn;
    }

    private static MenuFlyoutItem MakeMenuItem(string text, string? glyph, Action onClick, string? shortcut = null, bool isEnabled = true)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = isEnabled };
        if (!string.IsNullOrEmpty(glyph))
            item.Icon = new FontIcon { Glyph = glyph };
        if (!string.IsNullOrEmpty(shortcut))
            item.KeyboardAcceleratorTextOverride = shortcut;
        item.Click += (_, _) => onClick();
        return item;
    }
}
