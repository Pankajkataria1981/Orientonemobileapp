namespace Orient.Infrastructure;

public sealed class DatabaseOptions
{
    public const string Section = "Database";
    /// <summary>Connection string. Supply via environment variable Database__ConnectionString or user-secrets — never commit real credentials.</summary>
    public string ConnectionString { get; set; } = "";
    public int CommandTimeoutSeconds { get; set; } = 30;
}

public sealed class EvidenceStorageOptions
{
    public const string Section = "EvidenceStorage";
    /// <summary>Absolute folder, outside wwwroot, e.g. D:\OrientEvidence. Service account needs Modify; IIS anonymous user needs nothing.</summary>
    public string RootPath { get; set; } = "";
    public long MaxFileBytes { get; set; } = 10 * 1024 * 1024;
    public long MaxApkBytes { get; set; } = 200L * 1024 * 1024;
}

public sealed class OllamaOptions
{
    public const string Section = "Ollama";
    public string BaseUrl { get; set; } = "http://172.16.26.105:11434";
    public string VisionModel { get; set; } = "qwen2.5vl:7b";
    public string TextModel { get; set; } = "qwen3:14b";
    public int TimeoutSeconds { get; set; } = 180;
    public bool Enabled { get; set; } = true;
    /// <summary>
    /// How long Ollama keeps the model in memory after a request (Ollama's <c>keep_alive</c>). Server OCR is a background,
    /// advisory batch, so the default unloads it soon after each batch to free RAM on a small server. Use "5m"/"1h" to keep
    /// it warm on a box with spare memory, "-1" to keep it loaded indefinitely, or "0" to unload immediately after each call.
    /// </summary>
    public string KeepAlive { get; set; } = "30s";
    /// <summary>
    /// Security review L-06: optional key sent as "Authorization: Bearer" for an authenticating TLS reverse proxy in front of
    /// Ollama (Ollama itself has no authentication). Keep it in user-secrets / environment variables, never in appsettings.
    /// </summary>
    public string? ApiKey { get; set; }
    /// <summary>When true, a non-loopback http:// BaseUrl is refused (images are personal data). Set true once the TLS proxy is in place.</summary>
    public bool RequireHttps { get; set; }

    /// <summary>
    /// Optional secondary OCR endpoint used only when the primary is unavailable (e.g. the office Ollama is down) — or,
    /// if <see cref="FallbackOnLowConfidence"/> is set, also when the primary reads with low confidence. Typically a small
    /// local standby model (qwen2.5vl:3b) with a short KeepAlive so it stays unloaded until it is actually needed.
    /// Bound from "Ollama:Fallback"; leave null/Enabled=false for a single endpoint.
    /// </summary>
    public OllamaOptions? Fallback { get; set; }
    /// <summary>Also fall back to <see cref="Fallback"/> when the primary read's confidence is below <see cref="FallbackConfidenceThreshold"/>, not only when the primary is unavailable.</summary>
    public bool FallbackOnLowConfidence { get; set; }
    public double FallbackConfidenceThreshold { get; set; } = 0.5;

    /// <summary>True when images would cross the network unencrypted.</summary>
    public bool IsInsecureTransport() =>
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttp && !u.IsLoopback;
}

public sealed class JwtOptions
{
    public const string Section = "Jwt";
    public string Issuer { get; set; } = "OrientSmartFieldForce";
    public string Audience { get; set; } = "OrientMobile";
    /// <summary>HMAC-SHA256 signing key, at least 32 bytes, Base64. Supply via environment variable Jwt__SigningKey.</summary>
    public string SigningKey { get; set; } = "";
}
