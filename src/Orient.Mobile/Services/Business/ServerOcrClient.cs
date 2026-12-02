using System.Globalization;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.Services.Business;

/// <summary>
/// Capture-time server OCR. Posts a photo to <c>fuel/ocr</c> and returns the server vision model's structured reading —
/// the ACCURATE pre-fill source while the phone is online. The on-device OCR (ML Kit) is only the offline fallback.
/// Returns null when the phone is offline, the server model is unavailable/disabled, or the call fails for any reason;
/// the caller then pre-fills from on-device OCR instead. No image is persisted by this call (evidence upload is separate).
/// </summary>
public sealed class ServerOcrClient(ApiClient api, ILogger<ServerOcrClient> log)
{
    // A pump-side read must be snappy: cap the wait so a slow/hung model falls back to on-device OCR quickly.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(25);

    public async Task<ServerOcrResponse?> TryReadAsync(ServerOcrKind kind, byte[] jpeg, CancellationToken ct)
    {
        if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet) return null;
        try
        {
            var fields = new[] { new KeyValuePair<string, string>("kind", ((int)kind).ToString(CultureInfo.InvariantCulture)) };
            var resp = await api.PostMultipartAsync<ServerOcrResponse>(ApiRoutes.Fuel.Ocr, fields, jpeg, "image/jpeg", "capture.jpg", ct, Timeout);
            return resp is { Available: true, Success: true } ? resp : null;
        }
        catch (Exception ex)
        {
            // Server OCR is best-effort: a dropped connection (e.g. "Socket closed" on a phone whose OS tore down the
            // socket mid-request) or any other transport error must NEVER block capture — fall back to on-device OCR.
            // Catches everything, not just ApiException, because a raw SocketException is not an ApiException and would
            // otherwise surface as the generic "Could not save on the phone" error.
            log.LogInformation("Server OCR unavailable ({Err}); using on-device OCR.", ex.Message);
            return null;
        }
    }
}
