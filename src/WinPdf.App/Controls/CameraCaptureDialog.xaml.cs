using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage;
using WinPdf.App.Services;
using WinPdf.Core.Services;

namespace WinPdf.App.Controls;

/// <summary>
/// Unpackaged-compatible live webcam preview & photo capture dialog using Windows.Media.Capture.MediaCapture.
/// </summary>
public sealed partial class CameraCaptureDialog : ContentDialog
{
    private readonly List<DeviceInformation> _devices = [];
    private MediaCapture? _mediaCapture;
    private MediaFrameReader? _frameReader;
    private SoftwareBitmap? _latestFrame;
    private readonly Lock _frameLock = new();
    private bool _renderingFrame;
    private bool _closed;
    private bool _populatingDevices;
    private string? _activeDeviceId;

    public CameraCaptureDialog()
    {
        InitializeComponent();
        SystemEffectsService.AttachComboBox(CameraDeviceCombo);
        IsPrimaryButtonEnabled = false;
        Loaded += CameraCaptureDialog_Loaded;
        Opened += (_, _) => CameraDeviceCombo.Focus(FocusState.Programmatic);
        Closed += (_, _) => _ = StopCameraAsync(closing: true);
    }

    public string? CapturedPhotoPath { get; private set; }

    private async void CameraCaptureDialog_Loaded(object sender, RoutedEventArgs e)
    {
        await PopulateCamerasAsync();
    }

    private async void RefreshCameras_Click(object sender, RoutedEventArgs e)
    {
        await PopulateCamerasAsync();
    }

    private async Task PopulateCamerasAsync()
    {
        try
        {
            var found = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            if (_closed) return;

            _populatingDevices = true;
            _devices.Clear();
            CameraDeviceCombo.Items.Clear();
            foreach (var d in found)
            {
                _devices.Add(d);
                CameraDeviceCombo.Items.Add(d.Name);
            }
            _populatingDevices = false;

            if (_devices.Count == 0)
            {
                CameraDeviceCombo.IsEnabled = false;
                InitRing.IsActive = false;
                StatusText.Text = "No camera device detected on this PC.";
                return;
            }

            CameraDeviceCombo.IsEnabled = true;
            var selectIdx = 0;
            if (!string.IsNullOrEmpty(_activeDeviceId))
            {
                var foundIdx = _devices.FindIndex(d => d.Id == _activeDeviceId);
                if (foundIdx >= 0) selectIdx = foundIdx;
            }

            CameraDeviceCombo.SelectedIndex = selectIdx;
            if (_activeDeviceId != _devices[selectIdx].Id)
            {
                await StartCameraAsync(_devices[selectIdx].Id);
            }
        }
        catch (Exception ex)
        {
            _populatingDevices = false;
            InitRing.IsActive = false;
            StatusText.Text = $"Could not access camera: {ex.Message}";
        }
    }

    private async void CameraDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_populatingDevices || CameraDeviceCombo.SelectedIndex < 0 || CameraDeviceCombo.SelectedIndex >= _devices.Count)
            return;
        var nextId = _devices[CameraDeviceCombo.SelectedIndex].Id;
        if (nextId == _activeDeviceId) return;
        await StartCameraAsync(nextId);
    }

    private async Task StartCameraAsync(string deviceId)
    {
        _activeDeviceId = deviceId;
        await StopCameraAsync(closing: false);
        if (_closed) return;

        StatusOverlay.Visibility = Visibility.Visible;
        InitRing.IsActive = true;
        StatusText.Text = "Starting camera...";
        IsPrimaryButtonEnabled = false;

        try
        {
            var capture = new MediaCapture();
            var settings = new MediaCaptureInitializationSettings
            {
                VideoDeviceId = deviceId,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu
            };

            await capture.InitializeAsync(settings);
            if (_closed)
            {
                capture.Dispose();
                return;
            }

            _mediaCapture = capture;

            var colorSource = capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
                ?? capture.FrameSources.Values.FirstOrDefault();

            if (colorSource is not null)
            {
                var reader = await capture.CreateFrameReaderAsync(colorSource, MediaEncodingSubtypes.Bgra8);
                reader.FrameArrived += FrameReader_FrameArrived;
                var status = await reader.StartAsync();
                if (status == MediaFrameReaderStartStatus.Success)
                {
                    _frameReader = reader;
                    StatusOverlay.Visibility = Visibility.Collapsed;
                    InitRing.IsActive = false;
                    IsPrimaryButtonEnabled = true;
                    return;
                }
                reader.Dispose();
            }

            // Fallback: camera initialized even without live FrameReader
            InitRing.IsActive = false;
            StatusText.Text = "Camera ready. Click Capture to take a photo.";
            IsPrimaryButtonEnabled = true;
        }
        catch (Exception ex)
        {
            InitRing.IsActive = false;
            StatusText.Text = $"Camera unavailable: {ex.Message}";
        }
    }

    private void FrameReader_FrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        using var frame = sender.TryAcquireLatestFrame();
        var bmp = frame?.VideoMediaFrame?.SoftwareBitmap;
        if (bmp is null) return;

        var converted = SoftwareBitmap.Convert(bmp, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        lock (_frameLock)
        {
            _latestFrame?.Dispose();
            _latestFrame = converted;
        }

        if (_renderingFrame || _closed) return;
        _renderingFrame = true;

        DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                SoftwareBitmap? copy = null;
                lock (_frameLock)
                {
                    if (_latestFrame is not null)
                        copy = SoftwareBitmap.Copy(_latestFrame);
                }

                if (copy is not null)
                {
                    using (copy)
                    {
                        var source = PreviewImage.Source as SoftwareBitmapSource;
                        if (source is null)
                        {
                            source = new SoftwareBitmapSource();
                            PreviewImage.Source = source;
                        }
                        await source.SetBitmapAsync(copy);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                _renderingFrame = false;
            }
        });
    }

    private async void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            IsPrimaryButtonEnabled = false;
            var outPath = Path.Combine(PdfCreatorService.DraftCacheDirectory, $"camera_{Guid.NewGuid():N}.jpg");

            SoftwareBitmap? snapshot = null;
            lock (_frameLock)
            {
                if (_latestFrame is not null)
                    snapshot = SoftwareBitmap.Copy(_latestFrame);
            }

            if (snapshot is not null)
            {
                using (snapshot)
                {
                    var folder = await StorageFolder.GetFolderFromPathAsync(PdfCreatorService.DraftCacheDirectory);
                    var file = await folder.CreateFileAsync(Path.GetFileName(outPath), CreationCollisionOption.ReplaceExisting);
                    using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
                    encoder.SetSoftwareBitmap(snapshot);
                    await encoder.FlushAsync();
                    CapturedPhotoPath = file.Path;
                }
            }
            else if (_mediaCapture is not null)
            {
                var folder = await StorageFolder.GetFolderFromPathAsync(PdfCreatorService.DraftCacheDirectory);
                var file = await folder.CreateFileAsync(Path.GetFileName(outPath), CreationCollisionOption.ReplaceExisting);
                await _mediaCapture.CapturePhotoToStorageFileAsync(ImageEncodingProperties.CreateJpeg(), file);
                CapturedPhotoPath = file.Path;
            }
        }
        catch (Exception ex)
        {
            StatusOverlay.Visibility = Visibility.Visible;
            InitRing.IsActive = false;
            StatusText.Text = $"Capture failed: {ex.Message}";
            args.Cancel = true;
            IsPrimaryButtonEnabled = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task StopCameraAsync(bool closing)
    {
        if (closing) _closed = true;
        if (_frameReader is not null)
        {
            try
            {
                _frameReader.FrameArrived -= FrameReader_FrameArrived;
                await _frameReader.StopAsync();
            }
            catch { }
            _frameReader.Dispose();
            _frameReader = null;
        }

        if (_mediaCapture is not null)
        {
            _mediaCapture.Dispose();
            _mediaCapture = null;
        }

        lock (_frameLock)
        {
            _latestFrame?.Dispose();
            _latestFrame = null;
        }
    }
}
