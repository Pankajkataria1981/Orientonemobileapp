using CommunityToolkit.Maui.Core;
using Microsoft.Extensions.Logging;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Services;

namespace Orient.Mobile.Views;

/// <summary>
/// In-app capture (CommunityToolkit CameraView) with immediate on-device checks and retake:
/// - Document: back camera; sharpness (variance of Laplacian) and brightness.
/// - Selfie: front camera; exactly one face (android.media.FaceDetector) when EnableFaceVerification; optional liveness.
/// - AutoSelfie: front camera, NO shutter button; frames are captured periodically, the photo is taken automatically once
///   exactly one face has been stable for ~1.5 s (countdown shown). A manual button appears only after 20 s and the
///   result is flagged ManualCapture = true (sent to the server via the evidence/transaction).
/// </summary>
public partial class CameraCapturePage : ContentPage
{
    private const double MinDocumentSharpness = 0.30;
    private const double MinSelfieSharpness = 0.12;

    private readonly IImageProcessor _images;
    private readonly SettingsService _settings;
    private readonly VoiceGuidanceService _voice;
    private readonly ILogger<CameraCapturePage> _log;
    private CaptureRequest _request = new(CaptureMode.Document, EvidenceKind.VisitSupportingPhoto, "Camera_Capture");
    private TaskCompletionSource<CaptureResult?> _tcs = new();
    private readonly CancellationTokenSource _cts = new();
    private ProcessedImage? _accepted;
    private byte[]? _acceptedOcrJpeg;
    private DateTime _acceptedCapturedUtc;
    private bool? _liveness;
    private bool _manual;
    private bool _finished;
    private bool _started;
    private bool _working;
    private bool _zoomAvailable;

    public CameraCapturePage(IImageProcessor images, SettingsService settings, VoiceGuidanceService voice, ILogger<CameraCapturePage> log)
    {
        _images = images;
        _settings = settings;
        _voice = voice;
        _log = log;
        InitializeComponent();
    }

    private bool IsSelfie => _request.Mode is CaptureMode.Selfie or CaptureMode.AutoSelfie;

    /// <summary>Waits (max 5 s) until the CameraView has its platform handler, then one more frame for the native view to settle.</summary>
    private async Task WaitForCameraHandlerAsync()
    {
        for (var i = 0; i < 100 && Camera.Handler?.PlatformView == null; i++)
            await Task.Delay(50, _cts.Token);
        await Task.Delay(150, _cts.Token);
    }

    public Task<CaptureResult?> Start(CaptureRequest request)
    {
        _request = request;
        _tcs = new TaskCompletionSource<CaptureResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        TitleLabel.Text = LocalizationManager.T(request.TitleKey);
        InstructionLabel.Text = request.InstructionKey != null ? LocalizationManager.T(request.InstructionKey) : "";
        CaptureButton.IsVisible = request.Mode != CaptureMode.AutoSelfie;
        FaceGuide.IsVisible = IsSelfie;
        SizeDocGuide();
        return _tcs.Task;
    }

    /// <summary>Sizes and shows the document framing box to the request's ROI (document captures with an ROI only).</summary>
    private void SizeDocGuide()
    {
        var show = !IsSelfie && _request.Roi != null && _accepted == null;
        if (show && Camera.Width > 0 && Camera.Height > 0)
        {
            DocGuide.WidthRequest = Camera.Width * _request.Roi!.WidthFraction;
            DocGuide.HeightRequest = Camera.Height * _request.Roi.HeightFraction;
        }
        DocGuide.IsVisible = show && Camera.Width > 0;
        ZoomBar.IsVisible = _zoomAvailable && _accepted == null;
    }

    private void OnCameraSized(object? sender, EventArgs e) => SizeDocGuide();

    /// <summary>Enables the zoom slider for document captures when the setting is on and the camera reports a usable range.</summary>
    private void SetupZoom(CameraInfo camera)
    {
        _zoomAvailable = false;
        try
        {
            if (IsSelfie || !_settings.Current.GetBool(SettingKeys.EnableCaptureZoom)) return;
            var min = camera.MinimumZoomFactor <= 0 ? 1f : camera.MinimumZoomFactor;
            var max = camera.MaximumZoomFactor;
            if (max <= min) return;   // this camera has no usable zoom range
            ZoomSlider.Minimum = min;
            ZoomSlider.Maximum = max;
            ZoomSlider.Value = min;
            Camera.ZoomFactor = min;
            _zoomAvailable = true;
        }
        catch (Exception ex) { _log.LogInformation("Camera zoom unavailable: {Err}", ex.Message); }
        finally { SizeDocGuide(); }
    }

    private void OnZoomChanged(object? sender, ValueChangedEventArgs e)
    {
        try { Camera.ZoomFactor = (float)e.NewValue; } catch (Exception) { }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_started) return;
        _started = true;
        try
        {
            // OnAppearing can run before the CameraView's native handler is attached ("Unable to retrieve Handler").
            await WaitForCameraHandlerAsync();
            var cameras = await Camera.GetAvailableCameras(_cts.Token);
            var wanted = IsSelfie ? CameraPosition.Front : CameraPosition.Rear;
            var camera = cameras.FirstOrDefault(c => c.Position == wanted) ?? cameras.FirstOrDefault();
            if (camera == null)
            {
                await Dialogs.AlertAsync(LocalizationManager.T("Camera_Unavailable"));
                await FinishAsync(null);
                return;
            }
            Camera.SelectedCamera = camera;
            await Camera.StartCameraPreview(_cts.Token);
            SetupZoom(camera);
            if (_request.InstructionKey != null) _ = _voice.SpeakKeyAsync(_request.InstructionKey);
            if (_request.Mode == CaptureMode.AutoSelfie) _ = AutoCaptureLoopAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.LogError(ex, "Camera start failed");
            await Dialogs.AlertAsync(LocalizationManager.F("Camera_Error", ex.Message));
            await FinishAsync(null);
        }
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _cts.Cancel();
        try { Camera.StopCameraPreview(); } catch (Exception) { }
        _tcs.TrySetResult(null);
    }

    protected override bool OnBackButtonPressed()
    {
        _ = FinishAsync(null);
        return true;
    }

    private async void OnCancel(object? sender, EventArgs e) => await FinishAsync(null);

    private async Task<(byte[] Bytes, DateTime CapturedUtc)?> GrabAsync()
    {
        var capturedUtc = DateTime.UtcNow;
        await using var stream = await Camera.CaptureImage(_cts.Token);
        if (stream == null) return null;
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, _cts.Token);
        return (ms.ToArray(), capturedUtc);
    }

    private async void OnCapture(object? sender, EventArgs e)
    {
        if (_working)
        {
            // The auto-capture loop is analysing a frame almost all the time; the manual fallback button must still work,
            // so wait (max 3 s) for that frame instead of silently ignoring the tap.
            if (_request.Mode != CaptureMode.AutoSelfie) return;
            SetBusy(true);
            for (var i = 0; i < 30 && _working; i++)
            {
                try { await Task.Delay(100, _cts.Token); } catch (OperationCanceledException) { return; }
            }
            if (_working) { SetBusy(false); return; }
        }
        _working = true;
        SetBusy(true);
        try
        {
            // In AutoSelfie the button only exists as the 20 s fallback: record that the capture was manual.
            if (_request.Mode == CaptureMode.AutoSelfie) _manual = true;
            var grabbed = await GrabAsync();
            if (grabbed != null) await EvaluateAsync(grabbed.Value.Bytes, grabbed.Value.CapturedUtc);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowStatus(LocalizationManager.F("Camera_Error", ex.Message));
        }
        finally
        {
            SetBusy(false);
            _working = false;
        }
    }

    /// <summary>Runs the on-device checks. Returns true when the capture was accepted.</summary>
    private async Task<bool> EvaluateAsync(byte[] jpeg, DateTime capturedUtc)
    {
        ShowStatus(LocalizationManager.T("Camera_Checking"));
        var s = await _settings.GetAsync();
        var processed = await _images.ProcessAsync(jpeg, s.PhotoMaxDimension, s.PhotoCompressionQuality, detectFaces: IsSelfie, _cts.Token);
        var problem = QualityProblem(processed, s.GetBool(SettingKeys.EnableFaceVerification));
        if (problem != null)
        {
            ShowStatus(LocalizationManager.T(problem));
            _ = _voice.SpeakKeyAsync(problem);
            return false;
        }
        _liveness = null;
        if (IsSelfie && _request.RequireLiveness)
        {
            // Seed from DetectFacesAsync (not processed.Face) so the baseline and the loop use the same detector,
            // i.e. the same centre/size scale — otherwise the heuristic comparison would be meaningless.
            var seed = await _images.DetectFacesAsync(processed.Jpeg, _cts.Token);
            _liveness = await RunLivenessAsync(seed, s.LivenessMode);
            if (_liveness != true)
            {
                ShowStatus(LocalizationManager.T("Camera_LivenessFailed"));
                _ = _voice.SpeakKeyAsync("Camera_LivenessFailed");
                return false;
            }
        }
        _accepted = processed;
        _acceptedCapturedUtc = capturedUtc;
        // Crop to the framing box for OCR (full frame is still what we store as evidence). Never for selfies.
        _acceptedOcrJpeg = _request.Roi != null && !IsSelfie
            ? await _images.CropCenterAsync(processed.Jpeg, _request.Roi.WidthFraction, _request.Roi.HeightFraction, s.PhotoCompressionQuality, _cts.Token)
            : null;
        PreviewImage.Source = ImageSource.FromStream(() => new MemoryStream(processed.Jpeg));
        PreviewImage.IsVisible = true;
        FaceGuide.IsVisible = false;
        DocGuide.IsVisible = false;
        ZoomBar.IsVisible = false;
        HideStatus();
        if (_request.Mode == CaptureMode.AutoSelfie)
        {
            // No confirmation button for the automatic selfie.
            await Task.Delay(800);
            await FinishAsync(BuildResult());
        }
        else
        {
            CaptureButton.IsVisible = false;
            RetakeButton.IsVisible = true;
            UseButton.IsVisible = true;
        }
        return true;
    }

    private static string? QualityProblem(ProcessedImage p, bool faceVerification)
    {
        if (p.Quality.IsTooDark) return "Camera_TooDark";
        if (p.Quality.IsOverExposed) return "Camera_TooBright";
        if (p.Face != null && faceVerification)
        {
            if (p.Face.FaceCount == 0) return "Camera_NoFace";
            if (p.Face.FaceCount > 1) return "Camera_MultipleFaces";
        }
        var minSharp = p.Face != null ? MinSelfieSharpness : MinDocumentSharpness;
        return p.Quality.SharpnessScore < minSharp ? "Camera_Blurry" : null;
    }

    /// <summary>
    /// Active liveness: prompt the employee (turn head / blink / either) and sample frames continuously for a few
    /// seconds, passing as soon as the motion is seen. This replaces the old single before/after snapshot, which failed
    /// even when the employee did move. If "blink" is configured but the device detector has no eye data, it falls back
    /// to the head-turn challenge so the employee is never stuck. See <see cref="LivenessChallenge"/> for limitations.
    /// </summary>
    private async Task<bool> RunLivenessAsync(FaceObservation seed, LivenessMode mode)
    {
        var challenge = new LivenessChallenge(mode);
        if (challenge.Observe(seed)) return true;

        var promptKey = PromptKeyFor(mode);
        ShowStatus(LocalizationManager.T(promptKey));
        _ = _voice.SpeakKeyAsync(promptKey);

        var start = DateTime.UtcNow;
        var deadline = start + TimeSpan.FromSeconds(9);
        var fellBackFromBlink = false;
        while (DateTime.UtcNow < deadline && !_cts.IsCancellationRequested)
        {
            try { await Task.Delay(350, _cts.Token); } catch (OperationCanceledException) { return false; }
            var grab = await GrabAsync();
            if (grab == null) continue;
            var obs = (await _images.DetectFacesAsync(grab.Value.Bytes, _cts.Token)) with { TimestampUtc = grab.Value.CapturedUtc };
            if (challenge.Observe(obs)) return true;

            // "Blink" asked for, but this device's detector returns no eye data: switch to head-turn after ~3 s.
            if (!fellBackFromBlink && mode == LivenessMode.Blink && !challenge.BlinkSupported
                && DateTime.UtcNow - start > TimeSpan.FromSeconds(3))
            {
                fellBackFromBlink = true;
                challenge = new LivenessChallenge(LivenessMode.HeadTurn);
                challenge.Observe(obs);
                promptKey = "Camera_LivenessTurn";
                _ = _voice.SpeakKeyAsync(promptKey);
            }

            if (obs.FaceCount == 0) ShowStatus(LocalizationManager.T("Camera_LookAtCamera"));
            else if (obs.FaceCount > 1) ShowStatus(LocalizationManager.T("Camera_MultipleFaces"));
            else ShowStatus(LocalizationManager.T(promptKey));
        }
        return false;
    }

    private static string PromptKeyFor(LivenessMode mode) => mode switch
    {
        LivenessMode.Blink => "Camera_LivenessBlink",
        LivenessMode.Any => "Camera_LivenessAny",
        _ => "Camera_LivenessTurn",
    };

    private async Task AutoCaptureLoopAsync()
    {
        var started = DateTime.UtcNow;
        var tracker = new FaceStabilityTracker(started);
        while (!_cts.IsCancellationRequested && !_finished && _accepted == null)
        {
            try
            {
                if (tracker.ManualFallbackAllowed(DateTime.UtcNow) && !CaptureButton.IsVisible)
                {
                    MainThread.BeginInvokeOnMainThread(() => CaptureButton.IsVisible = true);
                    InstructionLabel.Text = LocalizationManager.T("Camera_ManualFallback");
                }
                if (_working) { await Task.Delay(300, _cts.Token); continue; }
                _working = true;
                try
                {
                    var grabbed = await GrabAsync();
                    if (grabbed == null) continue;
                    var obs = await _images.DetectFacesAsync(grabbed.Value.Bytes, _cts.Token) with { TimestampUtc = grabbed.Value.CapturedUtc };
                    var stable = tracker.Observe(obs);
                    if (obs.FaceCount == 0) ShowStatus(LocalizationManager.T("Camera_LookAtCamera"));
                    else if (obs.FaceCount > 1) ShowStatus(LocalizationManager.T("Camera_MultipleFaces"));
                    else ShowStatus(LocalizationManager.F("Camera_HoldStill", tracker.SecondsRemaining(DateTime.UtcNow) ?? 1.5));
                    if (stable && await EvaluateAsync(grabbed.Value.Bytes, grabbed.Value.CapturedUtc)) return;
                    if (stable) tracker = new FaceStabilityTracker(started); // checks failed: start a new stability window
                }
                finally
                {
                    _working = false;
                }
                await Task.Delay(250, _cts.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _log.LogWarning("Auto-capture frame failed: {Err}", ex.Message);
                try { await Task.Delay(500, _cts.Token); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private void OnRetake(object? sender, EventArgs e)
    {
        _accepted = null;
        _acceptedOcrJpeg = null;
        _liveness = null;
        PreviewImage.IsVisible = false;
        FaceGuide.IsVisible = IsSelfie;
        SizeDocGuide();
        RetakeButton.IsVisible = false;
        UseButton.IsVisible = false;
        CaptureButton.IsVisible = true;
        HideStatus();
    }

    private async void OnUse(object? sender, EventArgs e)
    {
        if (_accepted != null) await FinishAsync(BuildResult());
    }

    private CaptureResult BuildResult() => new(
        _accepted!.Jpeg, _request.Kind, _acceptedCapturedUtc, _accepted.Quality,
        IsSelfie ? _accepted.Face?.FaceCount : null, _liveness, _manual)
    { OcrJpeg = _acceptedOcrJpeg ?? _accepted.Jpeg };

    private async Task FinishAsync(CaptureResult? result)
    {
        if (_finished) return;
        _finished = true;
        _cts.Cancel();
        try { Camera.StopCameraPreview(); } catch (Exception) { }
        _tcs.TrySetResult(result);
        await MainThread.InvokeOnMainThreadAsync(() => Navigation.PopModalAsync(true));
    }

    private void ShowStatus(string text) => MainThread.BeginInvokeOnMainThread(() =>
    {
        StatusLabel.Text = text;
        StatusBorder.IsVisible = true;
    });

    private void HideStatus() => MainThread.BeginInvokeOnMainThread(() => StatusBorder.IsVisible = false);

    private void SetBusy(bool busy) => MainThread.BeginInvokeOnMainThread(() =>
    {
        Busy.IsVisible = Busy.IsRunning = busy;
        CaptureButton.IsEnabled = !busy;
    });
}
