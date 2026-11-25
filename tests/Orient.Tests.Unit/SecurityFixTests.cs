using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orient.Infrastructure;
using Orient.Infrastructure.Imaging;
using Orient.Infrastructure.Security;
using Orient.Infrastructure.Services;
using Orient.Mobile.Core;

namespace Orient.Tests.Unit;

/// <summary>Security review L-05: APK Signature Scheme v2 reader.</summary>
public class ApkSignatureReaderTests
{
    [Fact]
    public void Signed_apk_yields_the_certificate_fingerprint_and_a_valid_signature()
    {
        using var key = RSA.Create(2048);
        using var cert = SelfSigned(key, "CN=Orient Test Release");
        var apk = BuildApk(cert, key, tamper: false);

        var info = ApkSignatureReader.Read(new MemoryStream(apk));
        var signer = Assert.Single(info.Signers);
        Assert.Equal(2, signer.Scheme);
        Assert.True(signer.SignatureValid);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant(), signer.CertificateSha256);
        Assert.Contains("Orient Test Release", signer.Subject);
    }

    [Fact]
    public void Altered_signed_data_fails_signature_verification()
    {
        using var key = RSA.Create(2048);
        using var cert = SelfSigned(key, "CN=Orient Test Release");
        var info = ApkSignatureReader.Read(new MemoryStream(BuildApk(cert, key, tamper: true)));
        Assert.False(Assert.Single(info.Signers).SignatureValid);
    }

    [Fact]
    public void Certificate_of_another_key_does_not_validate()
    {
        using var key = RSA.Create(2048);
        using var attackerKey = RSA.Create(2048);
        using var genuineCert = SelfSigned(key, "CN=Orient Test Release");
        // the attacker copies the genuine certificate but can only sign with their own key
        var info = ApkSignatureReader.Read(new MemoryStream(BuildApk(genuineCert, attackerKey, tamper: false, publicKeyFrom: key)));
        Assert.False(Assert.Single(info.Signers).SignatureValid);
    }

    [Fact]
    public void Unsigned_zip_has_no_signers()
    {
        var info = ApkSignatureReader.Read(new MemoryStream(Zip()));
        Assert.Empty(info.Signers);
        Assert.False(info.HasSigningBlock);
        Assert.NotNull(info.Error);
    }

    [Fact]
    public void The_apk_built_from_this_solution_is_v2_signed_and_verifies()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OrientSmartFieldForce.sln"))) dir = dir.Parent;
        var apk = dir is null ? null : new[] { "Release", "Debug" }
            .Select(c => Path.Combine(dir.FullName, "src", "Orient.Mobile", "bin", c, "net10.0-android", "com.orientfashions.fieldforce-Signed.apk"))
            .FirstOrDefault(File.Exists);
        if (apk is null) Assert.Skip("No built APK found (build src/Orient.Mobile first).");
        using var fs = File.OpenRead(apk);
        var info = ApkSignatureReader.Read(fs);
        Assert.True(info.HasSigningBlock, info.Error);
        Assert.NotEmpty(info.Signers);
        Assert.All(info.Signers, s => Assert.True(s.SignatureValid));
    }

    private static X509Certificate2 SelfSigned(RSA key, string subject) =>
        new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(25));

    private static byte[] Zip()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        using (var w = new StreamWriter(zip.CreateEntry("AndroidManifest.xml").Open())) w.Write("<manifest/>");
        return ms.ToArray();
    }

    private static byte[] Lp(params byte[][] parts)
    {
        var body = parts.SelectMany(p => p).ToArray();
        var r = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(r, (uint)body.Length);
        body.CopyTo(r, 4);
        return r;
    }

    private static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    private static byte[] U64(ulong v) { var b = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); return b; }

    /// <summary>Builds a ZIP with an APK Signing Block (scheme v2, RSA PKCS#1 SHA-256) inserted before the central directory.</summary>
    private static byte[] BuildApk(X509Certificate2 cert, RSA signingKey, bool tamper, RSA? publicKeyFrom = null)
    {
        var zip = Zip();
        const uint alg = 0x0103;
        var digests = Lp(Lp(U32(alg), Lp(new byte[32])));
        var signedData = digests.Concat(Lp(Lp(cert.RawData))).Concat(Lp()).ToArray();
        var signature = signingKey.SignData(signedData, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (tamper) signedData[10] ^= 0xFF;
        var spki = (publicKeyFrom ?? signingKey).ExportSubjectPublicKeyInfo();
        var signer = Lp(signedData).Concat(Lp(Lp(U32(alg), Lp(signature)))).Concat(Lp(spki)).ToArray();
        var value = Lp(Lp(signer));
        var pair = U64((ulong)value.Length + 4).Concat(U32(0x7109871a)).Concat(value).ToArray();
        var size = (ulong)(pair.Length + 8 + 16);
        var block = U64(size).Concat(pair).Concat(U64(size)).Concat("APK Sig Block 42"u8.ToArray()).ToArray();

        var eocd = zip.Length - 22; // no archive comment
        Assert.Equal(0x06054b50u, BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(eocd)));
        var cdOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(eocd + 16));
        var apk = zip[..cdOffset].Concat(block).Concat(zip[cdOffset..]).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(apk.AsSpan(eocd + block.Length + 16), (uint)(cdOffset + block.Length));
        return apk;
    }
}

/// <summary>Security review L-09: the offline-unlock clock cannot be wound back.</summary>
public class TrustedClockTests
{
    private static readonly DateTime Server = new(2026, 11, 18, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Within_one_boot_time_follows_the_monotonic_counter_not_the_wall_clock()
    {
        var anchor = TrustedClock.FromServer(Server, elapsedMs: 1_000_000, bootId: 7, previous: default);
        // 3 hours later the user sets the phone clock back by 2 days
        var (now, _) = TrustedClock.Evaluate(anchor, Server.AddDays(-2), elapsedMs: 1_000_000 + 3 * 3_600_000L, bootId: 7);
        Assert.Equal(Server.AddHours(3), now);
        Assert.False(OfflineUnlockVerifier.IsOfflineWindowOpen(Server.AddHours(2), now!.Value));
    }

    [Fact]
    public void After_a_reboot_a_clock_set_back_closes_the_window()
    {
        var anchor = TrustedClock.FromServer(Server, 5_000_000, 7, default);
        var (seen, a2) = TrustedClock.Evaluate(anchor, Server.AddHours(10), 5_000_000 + 10 * 3_600_000L, 7);
        Assert.Equal(Server.AddHours(10), seen);
        // reboot (new boot id, counter restarted) and the wall clock now shows a time before what was already trusted
        var (now, _) = TrustedClock.Evaluate(a2, Server.AddHours(1), 60_000, 8);
        Assert.Null(now);
    }

    [Fact]
    public void After_a_normal_reboot_time_continues_from_the_wall_clock()
    {
        var anchor = TrustedClock.FromServer(Server, 5_000_000, 7, default);
        var (now, next) = TrustedClock.Evaluate(anchor, Server.AddHours(4), 60_000, 8);
        Assert.Equal(Server.AddHours(4), now);
        Assert.Equal(8, next.BootId);
        Assert.Equal(60_000, next.ElapsedMs);
    }

    [Fact]
    public void Legacy_session_without_anchor_starts_from_last_login_high_water_mark()
    {
        var legacy = new ClockAnchor(DateTime.MinValue, 0, 0, Server);
        Assert.Null(TrustedClock.Evaluate(legacy, Server.AddHours(-3), 10, 1).Now);
        Assert.Equal(Server.AddMinutes(30), TrustedClock.Evaluate(legacy, Server.AddMinutes(30), 10, 1).Now);
    }
}

/// <summary>Security review L-06: the Defender scanner is found automatically and scans a real file.</summary>
public class AntivirusTests
{
    [Theory]
    [InlineData(0, "Scan starting...\nScan finished.\nScanning C:\\x.bin found no threats.", AvScanResult.Clean)]
    [InlineData(2, "Scan starting...\nScan finished.\nScanning C:\\x.bin found 1 threats.", AvScanResult.Infected)]
    // Real output captured on the dev PC with Defender turned off: exit code 2 but NOT a detection
    [InlineData(2, "[Failed][0x80004005] Unspecified error\nCmdTool: Failed with hr = 0x80004005. Check MpCmdRun.log for more information", AvScanResult.Error)]
    [InlineData(5, "anything", AvScanResult.Error)]
    public void Defender_exit_codes_are_interpreted_safely(int exit, string output, AvScanResult expected) =>
        Assert.Equal(expected, DefenderAntivirusScanner.Interpret(exit, output));

    [Fact]
    public async Task Antivirus_scanner_auto_detects_Defender_and_never_reports_a_clean_file_as_infected()
    {
        if (DefenderAntivirusScanner.FindDefender() is null) Assert.Skip("Microsoft Defender (MpCmdRun.exe) is not installed on this machine.");
        var scanner = new DefenderAntivirusScanner(Options.Create(new ApiBehaviorOptions { AvScannerPath = "auto", AvScanTimeoutSeconds = 120 }),
            NullLogger<DefenderAntivirusScanner>.Instance);
        Assert.True(scanner.Enabled);
        var result = await scanner.ScanAsync("plain harmless text for the scanner"u8.ToArray(), TestContext.Current.CancellationToken);
        // Clean where Defender is active; Error (upload refused while fail-closed) where Defender is turned off, as on the dev PC.
        Assert.Contains(result, new[] { AvScanResult.Clean, AvScanResult.Error });
    }

    [Fact]
    public void Ollama_plain_http_on_the_network_is_flagged_as_insecure()
    {
        Assert.True(new OllamaOptions { BaseUrl = "http://172.16.26.105:11434" }.IsInsecureTransport());
        Assert.False(new OllamaOptions { BaseUrl = "https://ollama.orient.local" }.IsInsecureTransport());
        Assert.False(new OllamaOptions { BaseUrl = "http://localhost:11434" }.IsInsecureTransport());
    }
}
