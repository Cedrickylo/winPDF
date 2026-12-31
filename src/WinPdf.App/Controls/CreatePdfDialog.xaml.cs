using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinPdf.App.Services;
using WinPdf.Core.Services;
using WinRT.Interop;

namespace WinPdf.App.Controls;

public sealed partial class CreatePdfDialog : ContentDialog
{
    private readonly Window _ownerWindow;
    private bool _isImageTab;
    private string? _selectedImagePath;

    public CreatePdfDialog(
        Window ownerWindow,
        string? initialImagePath = null,
        string? initialTitle = null,
        string? initialAuthor = null,
        string? initialSubject = null,
        string? initialKeywords = null)
    {
        _ownerWindow = ownerWindow;
        InitializeComponent();
        SystemEffectsService.AttachComboBox(PaperTypeCombo);
        SystemEffectsService.AttachComboBox(PageSizeCombo);

        if (!string.IsNullOrWhiteSpace(initialTitle))
        {
            BlankTitleBox.Text = initialTitle;
            ImageTitleBox.Text = initialTitle;
        }

        AuthorBox.Text = initialAuthor ?? AppSettingsStore.Current.DefaultPdfAuthor ?? Environment.UserName;
        if (!string.IsNullOrEmpty(initialSubject))
            SubjectBox.Text = initialSubject;
        if (!string.IsNullOrEmpty(initialKeywords))
            KeywordsBox.Text = initialKeywords;

        if (!string.IsNullOrWhiteSpace(initialImagePath) && File.Exists(initialImagePath))
        {
            _isImageTab = true;
            _ = LoadImageFromPathAsync(initialImagePath);
        }

        UpdateTabState();
        Opened += (_, _) =>
        {
            var box = _isImageTab ? ImageTitleBox : BlankTitleBox;
            box.Focus(FocusState.Programmatic);
            box.SelectAll();
        };
    }

    public bool IsConfirmed { get; private set; }
    public bool TakePhotoRequested { get; private set; }
    public bool CreateFromImage => _isImageTab;
    public string? SelectedImagePath => _selectedImagePath;
    public string SelectedImageTitle => ImageTitleBox.Text;
    public string SelectedAuthor => AuthorBox.Text.Trim();
    public string SelectedSubject => SubjectBox.Text.Trim();
    public string SelectedKeywords => KeywordsBox.Text.Trim();

    public CreateBlankPdfOptions GetBlankOptions() => new(
        BlankTitleBox.Text,
        (BlankPaperType)Math.Clamp(PaperTypeCombo.SelectedIndex, 0, 6),
        (PdfPaperSizePreset)Math.Clamp(PageSizeCombo.SelectedIndex, 0, 14),
        OrientationRadios.SelectedIndex == 1,
        double.IsNaN(PageCountBox.Value) ? 1 : (int)Math.Clamp(PageCountBox.Value, 1, 500),
        SelectedAuthor,
        SelectedSubject,
        SelectedKeywords);

    private void UpdateTabState()
    {
        BlankDocumentPanel.Visibility = _isImageTab ? Visibility.Collapsed : Visibility.Visible;
        ImageDocumentPanel.Visibility = _isImageTab ? Visibility.Visible : Visibility.Collapsed;

        // Swap native Fluent button styles so Light/Dark theme colors always match cleanly
        var defaultStyle = (Style)Application.Current.Resources["DefaultButtonStyle"];
        var subtleStyle = (Style)Application.Current.Resources["SubtleButtonStyle"];
        BlankTabButton.Style = !_isImageTab ? defaultStyle : subtleStyle;
        ImageTabButton.Style = _isImageTab ? defaultStyle : subtleStyle;

        IsPrimaryButtonEnabled = !_isImageTab || !string.IsNullOrWhiteSpace(_selectedImagePath);
    }

    private void BlankTabButton_Click(object sender, RoutedEventArgs e)
    {
        _isImageTab = false;
        UpdateTabState();
    }

    private void ImageTabButton_Click(object sender, RoutedEventArgs e)
    {
        _isImageTab = true;
        UpdateTabState();
    }

    private async void UploadImage_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.Thumbnail,
            SuggestedStartLocation = PickerLocationId.PicturesLibrary
        };
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".gif");
        picker.FileTypeFilter.Add(".bmp");
        picker.FileTypeFilter.Add(".heic");

        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_ownerWindow));
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        await SetSelectedImageAsync(file);
    }

    private void TakePhoto_Click(object sender, RoutedEventArgs e)
    {
        // Close cleanly so MainWindow can present the live CameraCaptureDialog, then return here with the photo
        TakePhotoRequested = true;
        Hide();
    }

    private async Task LoadImageFromPathAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            await SetSelectedImageAsync(file);
        }
        catch
        {
        }
    }

    private async Task SetSelectedImageAsync(StorageFile file)
    {
        _selectedImagePath = file.Path;
        if (string.Equals(ImageTitleBox.Text.Trim(), "Untitled", StringComparison.OrdinalIgnoreCase))
        {
            ImageTitleBox.Text = Path.GetFileNameWithoutExtension(file.Name);
        }

        ImageStatusText.Text = file.Name;

        try
        {
            using var stream = await file.OpenReadAsync();
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            ImagePreview.Source = bmp;
            ImagePreview.Visibility = Visibility.Visible;
            PreviewPlaceholderText.Visibility = Visibility.Collapsed;
        }
        catch
        {
            ImagePreview.Visibility = Visibility.Collapsed;
            PreviewPlaceholderText.Text = file.Name;
            PreviewPlaceholderText.Visibility = Visibility.Visible;
        }

        UpdateTabState();
    }

    private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        IsConfirmed = true;
    }
}
