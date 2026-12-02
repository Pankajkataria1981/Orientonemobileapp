using Android.Gms.Extensions;
using Android.Graphics;
using Android.Media;
using Android.Runtime;
using Microsoft.Extensions.Logging;
using Orient.Mobile.Core;
using Orient.Mobile.Core.Ocr;
using Orient.Mobile.Services;
using Xamarin.Google.MLKit.Vision.Common;
using Xamarin.Google.MLKit.Vision.Face;
using Xamarin.Google.MLKit.Vision.Text;
using Xamarin.Google.MLKit.Vision.Text.Latin;
using MlFace = Xamarin.Google.MLKit.Vision.Face.Face;
using MlText = Xamarin.Google.MLKit.Vision.Text.Text;

namespace Orient.Mobile.Droid;

/// <summary>
/// Decode → EXIF rotation → downscale → JPEG re-encode (also strips EXIF/GPS metadata) → quality metrics
/// (variance of Laplacian, brightness) → face count with android.media.FaceDetector (upright frontal faces only).
/// </summary>
public sealed class AndroidImageProcessor : IImageProcessor
{
    private const int AnalysisSize = 512;
    private const int FaceDetectSize = 480;

    public Task<ProcessedImage> ProcessAsync(byte[] jpeg, int maxDimension, int quality, bool detectFaces, CancellationToken ct) => Task.Run(() =>
    {
        using var bitmap = DecodeOriented(jpeg, maxDimension) ?? throw new InvalidDataException("Image could not be decoded");
        var (w, h) = ImageMath.FitWithin(bitmap.Width, bitmap.Height, maxDimension);
        using var scaled = w == bitmap.Width && h == bitmap.Height ? null : Bitmap.CreateScaledBitmap(bitmap, w, h, true);
        var final = scaled ?? bitmap;
        using var ms = new MemoryStream();
        final.Compress(Bitmap.CompressFormat.Jpeg!, quality, ms);
        ct.ThrowIfCancellationRequested();
        var q = Evaluate(final);
        var face = detectFaces ? DetectFaces(final) : null;
        return new ProcessedImage(ms.ToArray(), final.Width, final.Height, q, face);
    }, ct);

    public Task<byte[]> CropCenterAsync(byte[] jpeg, double widthFraction, double heightFraction, int quality, CancellationToken ct) => Task.Run(() =>
    {
        if (widthFraction is <= 0 or > 1 || heightFraction is <= 0 or > 1) return jpeg;
        // The source is already the processed (EXIF-oriented, downscaled) JPEG, so decode at full size and keep orientation.
        using var bitmap = DecodeOriented(jpeg, int.MaxValue);
        if (bitmap == null) return jpeg;
        var cw = Math.Max(1, (int)Math.Round(bitmap.Width * widthFraction));
        var chh = Math.Max(1, (int)Math.Round(bitmap.Height * heightFraction));
        if (cw >= bitmap.Width && chh >= bitmap.Height) return jpeg;
        var x = (bitmap.Width - cw) / 2;
        var y = (bitmap.Height - chh) / 2;
        using var crop = Bitmap.CreateBitmap(bitmap, x, y, cw, chh);
        if (crop == null) return jpeg;
        using var ms = new MemoryStream();
        crop.Compress(Bitmap.CompressFormat.Jpeg!, quality, ms);
        ct.ThrowIfCancellationRequested();
        return ms.ToArray();
    }, ct);

    public async Task<FaceObservation> DetectFacesAsync(byte[] jpeg, CancellationToken ct)
    {
        using var bitmap = await Task.Run(() => DecodeOriented(jpeg, FaceDetectSize * 2), ct);
        if (bitmap == null) return new FaceObservation(DateTime.UtcNow, 0, 0, 0, 0, 0);
        // ML Kit gives head-yaw and eye-open probability (needed for a reliable head turn and for blink). If it cannot
        // initialise on this device, fall back to android.media.FaceDetector (face count / centre / size only).
        var rich = await DetectFacesMlAsync(bitmap, ct);
        return rich ?? await Task.Run(() => DetectFaces(bitmap), ct);
    }

    // --- ML Kit face detection (classification: eye-open probability; plus head Euler Y for turn detection) ---

    private IFaceDetector? _mlFace;
    private bool _mlFaceFailed;

    private IFaceDetector? MlFaceDetector
    {
        get
        {
            if (_mlFace != null || _mlFaceFailed) return _mlFace;
            try
            {
                var opts = new FaceDetectorOptions.Builder()
                    .SetPerformanceMode(FaceDetectorOptions.PerformanceModeFast)
                    .SetClassificationMode(FaceDetectorOptions.ClassificationModeAll)
                    .SetMinFaceSize(0.15f)
                    .Build();
                _mlFace = FaceDetection.GetClient(opts!);
            }
            catch (Exception ex)
            {
                _mlFaceFailed = true;
                System.Diagnostics.Debug.WriteLine($"ML Kit face detection unavailable: {ex.Message}");
            }
            return _mlFace;
        }
    }

    private async Task<FaceObservation?> DetectFacesMlAsync(Bitmap bitmap, CancellationToken ct)
    {
        var detector = MlFaceDetector;
        if (detector == null) return null; // unavailable -> caller uses the basic detector
        try
        {
            var image = InputImage.FromBitmap(bitmap, 0); // bitmap is already EXIF-oriented
            var result = await detector.Process(image).AsTask().WaitAsync(ct);
            var list = result as System.Collections.IList ?? result?.JavaCast<JavaList>();
            if (list == null || list.Count == 0) return new FaceObservation(DateTime.UtcNow, 0, 0, 0, 0, 0);

            MlFace? best = null;
            foreach (var item in list)
            {
                var f = item as MlFace ?? (item as Java.Lang.Object)?.JavaCast<MlFace>();
                if (f?.BoundingBox == null) continue;
                if (best?.BoundingBox == null || Area(f.BoundingBox) > Area(best.BoundingBox)) best = f;
            }
            if (best?.BoundingBox == null) return new FaceObservation(DateTime.UtcNow, 0, 0, 0, 0, 0);

            var box = best.BoundingBox;
            double w = bitmap.Width, h = bitmap.Height;
            var cx = (box.Left + box.Right) / 2.0 / w;
            var cy = (box.Top + box.Bottom) / 2.0 / h;
            var size = box.Width() / w;                 // face-box width as the size proxy (move-closer heuristic)
            double yaw = best.HeadEulerAngleY;          // degrees: +/- = turned left/right
            return new FaceObservation(DateTime.UtcNow, list.Count, cx, cy, size, 0.9,
                yaw, ToProbability(best.LeftEyeOpenProbability), ToProbability(best.RightEyeOpenProbability));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ML Kit face detect failed: {ex.Message}");
            return null; // transient failure -> fall back to the basic detector for this frame
        }
    }

    private static int Area(Android.Graphics.Rect r) => r.Width() * r.Height();

    private static double? ToProbability(Java.Lang.Float? p) => p == null ? null : p.FloatValue();

    internal static Bitmap? DecodeOriented(byte[] jpeg, int targetMax)
    {
        var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length, bounds);
        if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0) return null;
        var sample = 1;
        while (Math.Max(bounds.OutWidth, bounds.OutHeight) / (sample * 2) >= targetMax) sample *= 2;
        var opts = new BitmapFactory.Options { InSampleSize = sample, InPreferredConfig = Bitmap.Config.Argb8888 };
        var bmp = BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length, opts);
        if (bmp == null) return null;

        var degrees = 0;
        var mirror = false;
        try
        {
            using var stream = new MemoryStream(jpeg);
            var exif = new ExifInterface(stream);
            switch (exif.GetAttributeInt(ExifInterface.TagOrientation, 1))
            {
                case 3: degrees = 180; break;
                case 6: degrees = 90; break;
                case 8: degrees = 270; break;
                case 2: mirror = true; break;
                case 5: degrees = 90; mirror = true; break;
                case 7: degrees = 270; mirror = true; break;
                case 4: degrees = 180; mirror = true; break;
            }
        }
        catch (Exception) { }
        if (degrees == 0 && !mirror) return bmp;
        using var matrix = new Matrix();
        if (degrees != 0) matrix.PostRotate(degrees);
        if (mirror) matrix.PostScale(-1, 1);
        var rotated = Bitmap.CreateBitmap(bmp, 0, 0, bmp.Width, bmp.Height, matrix, true);
        if (!ReferenceEquals(rotated, bmp)) bmp.Recycle();
        return rotated;
    }

    private static ImageQuality Evaluate(Bitmap source)
    {
        var (w, h) = ImageMath.FitWithin(source.Width, source.Height, AnalysisSize);
        using var small = Bitmap.CreateScaledBitmap(source, w, h, true);
        var pixels = new int[w * h];
        small.GetPixels(pixels, 0, w, 0, 0, w, h);
        var gray = ImageMath.ArgbToGray(pixels);
        return ImageMath.Evaluate(gray, w, h);
    }

    private static FaceObservation DetectFaces(Bitmap source)
    {
        var (w, h) = ImageMath.FitWithin(source.Width, source.Height, FaceDetectSize);
        if (w % 2 == 1) w -= 1; // FaceDetector requires an even width
        using var scaled = Bitmap.CreateScaledBitmap(source, w, h, true);
        using var rgb565 = scaled.Copy(Bitmap.Config.Rgb565!, false);
        if (rgb565 == null) return new FaceObservation(DateTime.UtcNow, 0, 0, 0, 0, 0);
        const int maxFaces = 4;
        var faces = new FaceDetector.Face[maxFaces];
        using var detector = new FaceDetector(w, h, maxFaces);
        var count = detector.FindFaces(rgb565, faces);
        if (count <= 0) return new FaceObservation(DateTime.UtcNow, 0, 0, 0, 0, 0);
        var best = faces.Where(f => f != null).OrderByDescending(f => f!.Confidence()).First()!;
        using var mid = new Android.Graphics.PointF();
        best.GetMidPoint(mid);
        return new FaceObservation(DateTime.UtcNow, count, mid.X / w, mid.Y / h, best.EyesDistance() / w, best.Confidence());
    }
}

/// <summary>
/// Google ML Kit on-device text recognition (bundled Latin model — works offline). If ML Kit cannot initialise on the
/// device, IsAvailable is false and the UI asks the employee to type the value (server OCR verifies it later).
/// </summary>
public sealed class MlKitOcrService : IOcrService, IDisposable
{
    private readonly ILogger<MlKitOcrService> _log;
    private ITextRecognizer? _recognizer;
    private bool _failed;

    public MlKitOcrService(ILogger<MlKitOcrService> log) => _log = log;

    public bool IsAvailable => !_failed && (Recognizer != null);

    private ITextRecognizer? Recognizer
    {
        get
        {
            if (_recognizer != null || _failed) return _recognizer;
            try { _recognizer = TextRecognition.GetClient(TextRecognizerOptions.DefaultOptions); }
            catch (Exception ex)
            {
                _failed = true;
                _log.LogWarning("ML Kit text recognition unavailable: {Err}", ex.Message);
            }
            return _recognizer;
        }
    }

    public async Task<IReadOnlyList<OcrLine>> RecognizeAsync(byte[] jpeg, CancellationToken ct)
    {
        var recognizer = Recognizer;
        if (recognizer == null) return Array.Empty<OcrLine>();
        using var bitmap = await Task.Run(() => AndroidImageProcessor.DecodeOriented(jpeg, 2048), ct);
        if (bitmap == null) return Array.Empty<OcrLine>();
        try
        {
            var image = InputImage.FromBitmap(bitmap, 0);
            var result = await recognizer.Process(image).AsTask();
            var text = result as MlText ?? result?.JavaCast<MlText>();
            if (text == null) return Array.Empty<OcrLine>();
            var lines = new List<OcrLine>();
            foreach (var block in text.TextBlocks)
                foreach (var line in block.Lines)
                {
                    var conf = line.Confidence;
                    var box = line.BoundingBox; // pixel position so the plate parser can order stacked (two-line) plates
                    lines.Add(new OcrLine(line.Text ?? "", conf > 0 ? Math.Round(conf, 3) : null, box?.Top, box?.Left));
                }
            return lines;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("OCR failed: {Err}", ex.Message);
            return Array.Empty<OcrLine>();
        }
    }

    public void Dispose() => _recognizer?.Close();
}
