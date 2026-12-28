using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using WinPdf.App.ViewModels;
using WinPdf.Core.Annotations;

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
/// Builds native WinUI 3 <see cref="CommandBarFlyout"/> and <see cref="MenuFlyout"/> context menus
/// across every page and mode in WinPDF, with automatic Fluent backdrop and theme synchronization.
/// </summary>
public static class ContextMenuBuilder
{
    public static CommandBarFlyout BuildAnnotationMenu(
        DocumentTabViewModel vm,
        AnnotationItem item,
        DocumentContextMenuActions actions)
    {
        var flyout = new CommandBarFlyout { AlwaysExpanded = true };

        // Primary quick action bar (Delete / Duplicate / Edit Text / Print)
        var canEditText = item.Kind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox
            or AnnotationToolKind.Stamp or AnnotationToolKind.StickyNote or AnnotationToolKind.Link;
        if (canEditText)
        {
            flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE70F", "Edit text", actions.EditSelectedText));
        }
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE8C8", "Duplicate", actions.DuplicateSelected));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE74D", "Delete", actions.DeleteSelected));

        // Secondary vertical menu
        AddUndoRedoItems(flyout, flyout.SecondaryCommands, vm, actions);
        flyout.SecondaryCommands.Add(new AppBarSeparator());

        if (item.Kind is not (AnnotationToolKind.Image or AnnotationToolKind.Redact))
        {
            var (colorBtn, colorMenu) = MakeSubMenu("Color", "\uE790");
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
                var mi = MakeMenuItem(name, null, () => { flyout.Hide(); actions.SetSelectedColor(argb); });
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
            flyout.SecondaryCommands.Add(colorBtn);

            var (opacityBtn, opacityMenu) = MakeSubMenu("Opacity", "\uE793");
            foreach (var pct in new[] { 100, 80, 60, 40 })
            {
                var val = pct / 100.0;
                opacityMenu.Items.Add(MakeMenuItem($"{pct}%", null, () => { flyout.Hide(); actions.SetSelectedOpacity(val); }));
            }
            flyout.SecondaryCommands.Add(opacityBtn);
        }

        if (item.Kind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox or AnnotationToolKind.Link)
        {
            var (fontBtn, fontMenu) = MakeSubMenu("Font size", "\uE8D2");
            foreach (var sz in new[] { 10.0, 12.0, 14.0, 18.0, 24.0, 32.0 })
            {
                fontMenu.Items.Add(MakeMenuItem($"{sz:0} pt", null, () => { flyout.Hide(); actions.SetSelectedFontSize(sz); }));
            }
            flyout.SecondaryCommands.Add(fontBtn);
        }

        if (AnnotationRotationMath.IsRotatableKind(item.Kind))
        {
            var (rotBtn, rotMenu) = MakeSubMenu("Rotate", "\uE7AD");
            rotMenu.Items.Add(MakeMenuItem("Rotate left 90°", null, () => { flyout.Hide(); actions.RotateSelectedBy(-90); }));
            rotMenu.Items.Add(MakeMenuItem("Rotate right 90°", null, () => { flyout.Hide(); actions.RotateSelectedBy(90); }));
            rotMenu.Items.Add(MakeMenuItem("Reset rotation (0°)", null, () => { flyout.Hide(); actions.ResetSelectedRotation(); }));
            flyout.SecondaryCommands.Add(rotBtn);
        }

        flyout.SecondaryCommands.Add(new AppBarSeparator());
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE72D", "Properties", () => actions.SwitchMode(AppWorkspaceMode.Edit)));
        SystemEffectsService.ApplyToFlyout(flyout);
        return flyout;
    }

    public static CommandBarFlyout BuildDocumentPageMenu(
        DocumentTabViewModel vm,
        int pageIndex,
        DocumentContextMenuActions actions)
    {
        var flyout = vm.ActiveMode switch
        {
            AppWorkspaceMode.Annotate => BuildAnnotateModeMenu(vm, actions),
            AppWorkspaceMode.Edit => BuildEditModeMenu(vm, pageIndex, actions),
            AppWorkspaceMode.Convert => BuildConvertModeMenu(vm, actions),
            _ => BuildReadModeMenu(vm, pageIndex, actions)
        };

        if (actions.HasTextSelection)
        {
            var insertIdx = 0;
            if (actions.CopySelectedText is { } copySel)
                flyout.SecondaryCommands.Insert(insertIdx++, MakeBarItem(flyout, "\uE8C8", "Copy", copySel, "Ctrl+C"));
            if (actions.HighlightSelectedText is { } hlSel)
                flyout.SecondaryCommands.Insert(insertIdx++, MakeBarItem(flyout, "\uE7E6", "Highlight selection", hlSel));
            if (actions.UnderlineSelectedText is { } ulSel)
                flyout.SecondaryCommands.Insert(insertIdx++, MakeBarItem(flyout, "\uE8DC", "Underline selection", ulSel));
            if (actions.StrikethroughSelectedText is { } stSel)
                flyout.SecondaryCommands.Insert(insertIdx++, MakeBarItem(flyout, "\uEDE0", "Strikethrough selection", stSel));
            if (insertIdx > 0)
                flyout.SecondaryCommands.Insert(insertIdx, new AppBarSeparator());
        }

        SystemEffectsService.ApplyToFlyout(flyout);
        return flyout;
    }

    public static MenuFlyout BuildTextSelectionMenu(DocumentContextMenuActions actions)
    {
        var flyout = new MenuFlyout
        {
            Placement = FlyoutPlacementMode.Top
        };

        if (actions.CopySelectedText is { } copyItem)
            flyout.Items.Add(MakeMenuItem("Copy text", "\uE8C8", copyItem, "Ctrl+C"));
        if (actions.HighlightSelectedText is { } hlItem)
            flyout.Items.Add(MakeMenuItem("Highlight selection", "\uE7E6", hlItem));
        if (actions.UnderlineSelectedText is { } ulItem)
            flyout.Items.Add(MakeMenuItem("Underline selection", "\uE8DC", ulItem));
        if (actions.StrikethroughSelectedText is { } stItem)
            flyout.Items.Add(MakeMenuItem("Strikethrough selection", "\uEDE0", stItem));

        if (actions.SelectAllPageText is not null || actions.ClearTextSelection is not null)
            flyout.Items.Add(new MenuFlyoutSeparator());
        if (actions.SelectAllPageText is { } selAll)
            flyout.Items.Add(MakeMenuItem("Select all on page", "\uE8B3", selAll, "Ctrl+A"));
        if (actions.ClearTextSelection is { } clearSel)
            flyout.Items.Add(MakeMenuItem("Clear selection", "\uE894", clearSel, "Esc"));

        SystemEffectsService.ApplyToFlyout(flyout);
        return flyout;
    }

    private static CommandBarFlyout BuildReadModeMenu(
        DocumentTabViewModel vm,
        int pageIndex,
        DocumentContextMenuActions actions)
    {
        var flyout = new CommandBarFlyout { AlwaysExpanded = true };

        // PDFgear-style compact quick action top bar
        var delBtn = MakeBarButton(flyout, "\uE74D", "Delete selected annotation", actions.DeleteSelected);
        delBtn.IsEnabled = vm.SelectedAnnotation is not null;
        flyout.PrimaryCommands.Add(delBtn);
        flyout.PrimaryCommands.Add(MakeRotateLeftBarButton(flyout, actions.RotatePageLeft));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE7AD", "Rotate right 90°", actions.RotatePageRight));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE749", "Print", actions.Print));

        // Vertical menu
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE721", "Find in document", actions.Search, "Ctrl+F"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8A3", "Reset zoom", actions.ResetZoom, "Ctrl+0"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8C8", $"Copy page {pageIndex + 1} text", actions.CopyPageText));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8B3", "Copy all text", actions.CopyAllDocumentText));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8A4", "Add bookmark", actions.AddBookmark, "Ctrl+B"));
        flyout.SecondaryCommands.Add(new AppBarSeparator());

        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE786", "Slideshow", actions.StartSlideshow, "F5"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE740", "Full screen", actions.ToggleFullScreen, "F11"));
        flyout.SecondaryCommands.Add(new AppBarSeparator());

        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE70F", "Switch to Annotate", () => actions.SwitchMode(AppWorkspaceMode.Annotate)));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8D2", "Switch to Edit", () => actions.SwitchMode(AppWorkspaceMode.Edit)));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE80A", "Switch to Organize", () => actions.SwitchMode(AppWorkspaceMode.Organize)));
        flyout.SecondaryCommands.Add(MakeConvertSubMenu(flyout, actions));

        if (vm.CanUndoAny || vm.CanRedoAny)
        {
            flyout.SecondaryCommands.Add(new AppBarSeparator());
            AddUndoRedoItems(flyout, flyout.SecondaryCommands, vm, actions);
        }

        flyout.SecondaryCommands.Add(new AppBarSeparator());
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE946", "Document properties", actions.DocumentProperties, "Ctrl+D"));
        return flyout;
    }

    private static CommandBarFlyout BuildAnnotateModeMenu(
        DocumentTabViewModel vm,
        DocumentContextMenuActions actions)
    {
        var flyout = new CommandBarFlyout { AlwaysExpanded = true };

        // Primary quick tool bar: 6 core markup/draw icons (fits on one row with zero overflow)
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE8B0", "Select / Move", () => actions.SelectTool(AnnotationToolKind.None)));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE7E6", "Highlight", () => actions.SelectTool(AnnotationToolKind.Highlight)));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE8DC", "Underline", () => actions.SelectTool(AnnotationToolKind.Underline)));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uEDE0", "Strikethrough", () => actions.SelectTool(AnnotationToolKind.Strikethrough)));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uEE56", "Ink / Pen", () => actions.SelectTool(AnnotationToolKind.Ink)));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE75C", "Eraser", () => actions.SelectTool(AnnotationToolKind.Eraser)));

        // Remaining annotation tools as clean single-label secondary menu items
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8D2", "Text box", () => actions.SelectTool(AnnotationToolKind.TextBox)));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE90A", "Sticky note", () => actions.SelectTool(AnnotationToolKind.StickyNote)));

        var (shapesBtn, shapesMenu) = MakeSubMenu("Shapes", "\uF158");
        shapesMenu.Items.Add(MakeMenuItem("Rectangle", "\uF158", () => { flyout.Hide(); actions.SelectTool(AnnotationToolKind.Rectangle); }));
        shapesMenu.Items.Add(MakeMenuItem("Oval", "\uEA3A", () => { flyout.Hide(); actions.SelectTool(AnnotationToolKind.Ellipse); }));
        shapesMenu.Items.Add(MakeMenuItem("Arrow", "\uE72A", () => { flyout.Hide(); actions.SelectTool(AnnotationToolKind.Arrow); }));
        shapesMenu.Items.Add(MakeMenuItem("Line", "\uE94E", () => { flyout.Hide(); actions.SelectTool(AnnotationToolKind.Line); }));
        flyout.SecondaryCommands.Add(shapesBtn);

        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE7C1", "Stamp", () => actions.SelectTool(AnnotationToolKind.Stamp)));
        flyout.SecondaryCommands.Add(new AppBarSeparator());

        AddUndoRedoItems(flyout, flyout.SecondaryCommands, vm, actions);
        flyout.SecondaryCommands.Add(new AppBarSeparator());
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8A3", "Reset zoom", actions.ResetZoom, "Ctrl+0"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8C8", "Copy page text", actions.CopyPageText));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8B3", "Copy all text", actions.CopyAllDocumentText));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8A4", "Add bookmark", actions.AddBookmark, "Ctrl+B"));
        flyout.SecondaryCommands.Add(new AppBarSeparator());
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE7AD", "Rotate right 90°", actions.RotatePageRight));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE749", "Print", actions.Print, "Ctrl+P"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE946", "Document properties", actions.DocumentProperties, "Ctrl+D"));
        return flyout;
    }

    private static CommandBarFlyout BuildEditModeMenu(
        DocumentTabViewModel vm,
        int pageIndex,
        DocumentContextMenuActions actions)
    {
        var flyout = new CommandBarFlyout { AlwaysExpanded = true };

        // PDFgear-style top bar: Delete / Rotate Left / Rotate Right / Print
        var delBtn = MakeBarButton(flyout, "\uE74D", "Delete selected annotation", actions.DeleteSelected);
        delBtn.IsEnabled = vm.SelectedAnnotation is not null;
        flyout.PrimaryCommands.Add(delBtn);
        flyout.PrimaryCommands.Add(MakeRotateLeftBarButton(flyout, actions.RotatePageLeft));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE7AD", "Rotate right 90°", actions.RotatePageRight));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE749", "Print", actions.Print));

        // PDFgear-style Edit / Organize / Convert vertical list with native shortcuts & submenus
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8D2", "Edit text", actions.AddTextTool));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8A4", "Add bookmark", actions.AddBookmark, "Ctrl+B"));
        flyout.SecondaryCommands.Add(MakeMergeSplitSubMenu(flyout, actions));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE7B8", "Compress PDF", actions.CompressPdf));
        flyout.SecondaryCommands.Add(new AppBarSeparator());

        var (insertBtn, insertMenu) = MakeSubMenu("Insert pages", "\uE710");
        insertMenu.Items.Add(MakeMenuItem("Blank page...", "\uE8A5", () => { flyout.Hide(); actions.InsertBlankPage(); }));
        insertMenu.Items.Add(MakeMenuItem("From PDF...", "\uE8E5", () => { flyout.Hide(); actions.InsertFromPdf(); }));
        flyout.SecondaryCommands.Add(insertBtn);

        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE74D", $"Delete page {pageIndex + 1}", actions.DeleteCurrentPage, "Ctrl+Shift+D"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8A7", "Extract pages...", actions.ExtractPages, "Ctrl+Shift+E"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE7A8", "Crop pages...", actions.CropPages, "Ctrl+Shift+C"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE744", "Page resize...", actions.ResizePages, "Ctrl+Shift+R"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8F1", "OCR pages...", actions.OcrMakeSearchable, "Ctrl+Shift+O"));
        flyout.SecondaryCommands.Add(new AppBarSeparator());

        var (addBtn, addMenu) = MakeSubMenu("Add...", "\uE710");
        addMenu.Items.Add(MakeMenuItem("Text", "\uE8D2", () => { flyout.Hide(); actions.AddTextTool(); }));
        addMenu.Items.Add(MakeMenuItem("Image...", "\uEB9F", () => { flyout.Hide(); actions.AddImageTool(); }));
        addMenu.Items.Add(MakeMenuItem("Link", "\uE71B", () => { flyout.Hide(); actions.AddLinkTool(); }));
        addMenu.Items.Add(MakeMenuItem("Signature...", "\uE929", () => { flyout.Hide(); actions.AddSignatureTool(); }));
        addMenu.Items.Add(MakeMenuItem("Redaction", "\uE730", () => { flyout.Hide(); actions.AddRedactTool(); }));
        addMenu.Items.Add(MakeMenuItem("Attachment...", "\uE723", () => { flyout.Hide(); actions.AttachFile(); }));
        flyout.SecondaryCommands.Add(addBtn);

        flyout.SecondaryCommands.Add(MakeConvertSubMenu(flyout, actions));

        if (vm.CanUndoAny || vm.CanRedoAny)
        {
            flyout.SecondaryCommands.Add(new AppBarSeparator());
            AddUndoRedoItems(flyout, flyout.SecondaryCommands, vm, actions);
        }

        flyout.SecondaryCommands.Add(new AppBarSeparator());
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE946", "Document properties", actions.DocumentProperties, "Ctrl+D"));
        return flyout;
    }

    private static CommandBarFlyout BuildConvertModeMenu(
        DocumentTabViewModel vm,
        DocumentContextMenuActions actions)
    {
        var flyout = new CommandBarFlyout { AlwaysExpanded = true };

        flyout.PrimaryCommands.Add(MakeRotateLeftBarButton(flyout, actions.RotatePageLeft));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE7AD", "Rotate right 90°", actions.RotatePageRight));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE749", "Print", actions.Print));

        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8A5", "Export to Word (.docx)", actions.ConvertToWord));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE80A", "Export to Excel (.xlsx)", actions.ConvertToExcel));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE786", "Export to PowerPoint (.pptx)", actions.ConvertToPowerPoint));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uEB9F", "Export to PNG images", actions.ConvertToPng));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uEB9F", "Export to JPEG images", actions.ConvertToJpeg));
        flyout.SecondaryCommands.Add(new AppBarSeparator());
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8F1", "Extract text with OCR", actions.OcrExtract));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE721", "Make PDF searchable (OCR)", actions.OcrMakeSearchable, "Ctrl+Shift+O"));
        flyout.SecondaryCommands.Add(new AppBarSeparator());
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8A3", "Reset zoom", actions.ResetZoom, "Ctrl+0"));
        AddUndoRedoItems(flyout, flyout.SecondaryCommands, vm, actions);
        flyout.SecondaryCommands.Add(new AppBarSeparator());
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE946", "Document properties", actions.DocumentProperties, "Ctrl+D"));
        return flyout;
    }

    public static CommandBarFlyout BuildOrganizeCardMenu(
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
        var flyout = new CommandBarFlyout { AlwaysExpanded = true };

        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE74D", "Delete", delete));
        flyout.PrimaryCommands.Add(MakeRotateLeftBarButton(flyout, rotateLeft));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE7AD", "Rotate right 90°", rotateRight));
        flyout.PrimaryCommands.Add(MakeBarButton(flyout, "\uE8C8", "Duplicate", duplicate));

        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8A5", "Open in Read mode", openInRead));
        flyout.SecondaryCommands.Add(new AppBarSeparator());
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE710", "Insert blank page before", insertBefore));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE710", "Insert blank page after", insertAfter));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8E5", "Insert from PDF...", insertPdf));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8A7", "Extract selected...", extractSelected, "Ctrl+Shift+E"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE7A8", "Crop pages...", cropPages, "Ctrl+Shift+C"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE744", "Page resize...", resizePages, "Ctrl+Shift+R"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE7B8", "Compress PDF", compressPdf));
        flyout.SecondaryCommands.Add(new AppBarSeparator());
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8B3", "Select all", selectAll, "Ctrl+A"));
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE8E6", "Clear selection", clearSelection));
        flyout.SecondaryCommands.Add(new AppBarSeparator());

        var undoItem = MakeBarItem(flyout, "\uE7A7", "Undo", undo, "Ctrl+Z");
        undoItem.IsEnabled = vm.CanUndoAny;
        flyout.SecondaryCommands.Add(undoItem);
        var redoItem = MakeBarItem(flyout, "\uE7A6", "Redo", redo, "Ctrl+Y");
        redoItem.IsEnabled = vm.CanRedoAny;
        flyout.SecondaryCommands.Add(redoItem);

        flyout.SecondaryCommands.Add(new AppBarSeparator());
        flyout.SecondaryCommands.Add(MakeBarItem(flyout, "\uE749", "Print", print, "Ctrl+P"));

        SystemEffectsService.ApplyToFlyout(flyout);
        return flyout;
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
        mf.Items.Add(MakeMenuItem("Insert blank page...", "\uE710", insertBlank));
        mf.Items.Add(MakeMenuItem("Insert from PDF...", "\uE8E5", insertPdf));
        mf.Items.Add(MakeMenuItem("Merge PDFs...", "\uE8AB", mergeSplit));
        mf.Items.Add(new MenuFlyoutSeparator());
        mf.Items.Add(MakeMenuItem("Select all", "\uE8B3", selectAll, "Ctrl+A"));
        mf.Items.Add(MakeMenuItem("Clear selection", "\uE8E6", clearSelection));
        mf.Items.Add(new MenuFlyoutSeparator());

        var u = MakeMenuItem("Undo", "\uE7A7", undo, "Ctrl+Z");
        u.IsEnabled = vm.CanUndoAny;
        mf.Items.Add(u);
        var r = MakeMenuItem("Redo", "\uE7A6", redo, "Ctrl+Y");
        r.IsEnabled = vm.CanRedoAny;
        mf.Items.Add(r);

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
        CommandBarFlyout flyout,
        IList<ICommandBarElement> target,
        DocumentTabViewModel vm,
        DocumentContextMenuActions actions)
    {
        var undoText = vm.NextUndoLabel is string ul ? $"Undo {ul}" : "Undo";
        var redoText = vm.NextRedoLabel is string rl ? $"Redo {rl}" : "Redo";

        var undoItem = MakeBarItem(flyout, "\uE7A7", undoText, actions.Undo, "Ctrl+Z");
        undoItem.IsEnabled = vm.CanUndoAny;
        target.Add(undoItem);

        var redoItem = MakeBarItem(flyout, "\uE7A6", redoText, actions.Redo, "Ctrl+Y");
        redoItem.IsEnabled = vm.CanRedoAny;
        target.Add(redoItem);
    }

    private static AppBarButton MakeMergeSplitSubMenu(CommandBarFlyout ownerFlyout, DocumentContextMenuActions actions)
    {
        var sub = new MenuFlyout();
        sub.Items.Add(MakeMenuItem("Merge PDFs...", "\uE8AB", () => { ownerFlyout.Hide(); actions.MergePdfs(); }));
        sub.Items.Add(MakeMenuItem("Split PDF...", "\uE8B7", () => { ownerFlyout.Hide(); actions.SplitPdf(); }));
        SystemEffectsService.ApplyToFlyout(sub);

        return new AppBarButton
        {
            Label = "Merge and split",
            Icon = new FontIcon { Glyph = "\uE8AB" },
            Flyout = sub
        };
    }

    private static AppBarButton MakeConvertSubMenu(CommandBarFlyout ownerFlyout, DocumentContextMenuActions actions)
    {
        var sub = new MenuFlyout();
        sub.Items.Add(MakeMenuItem("Word (.docx)", "\uE8A5", () => { ownerFlyout.Hide(); actions.ConvertToWord(); }));
        sub.Items.Add(MakeMenuItem("Excel (.xlsx)", "\uE80A", () => { ownerFlyout.Hide(); actions.ConvertToExcel(); }));
        sub.Items.Add(MakeMenuItem("PowerPoint (.pptx)", "\uE786", () => { ownerFlyout.Hide(); actions.ConvertToPowerPoint(); }));
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeMenuItem("PNG images", "\uEB9F", () => { ownerFlyout.Hide(); actions.ConvertToPng(); }));
        sub.Items.Add(MakeMenuItem("JPEG images", "\uEB9F", () => { ownerFlyout.Hide(); actions.ConvertToJpeg(); }));
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeMenuItem("RTF", "\uE8A5", () => { ownerFlyout.Hide(); actions.ConvertToRtf(); }));
        sub.Items.Add(MakeMenuItem("HTML", "\uE774", () => { ownerFlyout.Hide(); actions.ConvertToHtml(); }));
        sub.Items.Add(MakeMenuItem("XML", "\uE943", () => { ownerFlyout.Hide(); actions.ConvertToXml(); }));
        sub.Items.Add(MakeMenuItem("Plain text (.txt)", "\uE8A5", () => { ownerFlyout.Hide(); actions.ConvertToText(); }));
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeMenuItem("OCR extract text...", "\uE8F1", () => { ownerFlyout.Hide(); actions.OcrExtract(); }));
        sub.Items.Add(MakeMenuItem("Make searchable (OCR)...", "\uE721", () => { ownerFlyout.Hide(); actions.OcrMakeSearchable(); }));
        SystemEffectsService.ApplyToFlyout(sub);

        return new AppBarButton
        {
            Label = "Convert to",
            Icon = new FontIcon { Glyph = "\uE8AB" },
            Flyout = sub
        };
    }

    private static (AppBarButton Button, MenuFlyout Menu) MakeSubMenu(string label, string glyph)
    {
        var sub = new MenuFlyout();
        SystemEffectsService.ApplyToFlyout(sub);
        var btn = new AppBarButton
        {
            Label = label,
            Icon = new FontIcon { Glyph = glyph },
            Flyout = sub
        };
        return (btn, sub);
    }

    private static AppBarButton MakeBarButton(CommandBarFlyout ownerFlyout, string glyph, string tooltip, Action onClick)
    {
        var btn = new AppBarButton
        {
            Icon = new FontIcon { Glyph = glyph },
            Label = tooltip,
            LabelPosition = CommandBarLabelPosition.Collapsed,
            Width = 44,
            MinWidth = 40,
            Height = 40
        };
        ToolTipService.SetToolTip(btn, tooltip);
        btn.Click += (_, _) =>
        {
            ownerFlyout.Hide();
            onClick();
        };
        return btn;
    }

    private static AppBarButton MakeRotateLeftBarButton(CommandBarFlyout ownerFlyout, Action onClick)
    {
        var icon = new FontIcon
        {
            Glyph = "\uE7AD",
            RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
            RenderTransform = new ScaleTransform { ScaleX = -1 }
        };
        var btn = new AppBarButton
        {
            Icon = icon,
            Label = "Rotate left 90°",
            LabelPosition = CommandBarLabelPosition.Collapsed,
            Width = 44,
            MinWidth = 40,
            Height = 40
        };
        ToolTipService.SetToolTip(btn, "Rotate left 90°");
        btn.Click += (_, _) =>
        {
            ownerFlyout.Hide();
            onClick();
        };
        return btn;
    }

    private static AppBarButton MakeBarItem(CommandBarFlyout ownerFlyout, string glyph, string label, Action onClick, string? shortcut = null)
    {
        var btn = new AppBarButton
        {
            Icon = new FontIcon { Glyph = glyph },
            Label = label
        };
        if (!string.IsNullOrEmpty(shortcut))
            btn.KeyboardAcceleratorTextOverride = shortcut;
        btn.Click += (_, _) =>
        {
            ownerFlyout.Hide();
            onClick();
        };
        return btn;
    }

    private static MenuFlyoutItem MakeMenuItem(string text, string? glyph, Action onClick, string? shortcut = null)
    {
        var item = new MenuFlyoutItem { Text = text };
        if (!string.IsNullOrEmpty(glyph))
            item.Icon = new FontIcon { Glyph = glyph };
        if (!string.IsNullOrEmpty(shortcut))
            item.KeyboardAcceleratorTextOverride = shortcut;
        item.Click += (_, _) => onClick();
        return item;
    }
}
