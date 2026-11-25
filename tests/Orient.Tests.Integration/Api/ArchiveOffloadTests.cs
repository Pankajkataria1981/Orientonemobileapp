using Microsoft.Extensions.DependencyInjection;
using Orient.Application.Abstractions;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Operations;
using Orient.Infrastructure.Services;

namespace Orient.Tests.Integration.Api;

/// <summary>Option B photo offload: the server deletes an evidence file only after the office agent has confirmed a
/// checksum-matched copy, only when enabled, and only past the configured age; and an offloaded file can be restored.</summary>
[Collection(ApiCollection.Name)]
public sealed class ArchiveOffloadTests(ApiFixture f)
{
    private async Task<(Guid EvidenceId, byte[] Bytes, string StoragePath)> ClosedSelfieAsync()
    {
        var s = await f.NewSessionAsync();
        var jpeg = TestData.Jpeg(Random.Shared.Next(10000, 99999));
        var selfie = TestData.Evidence(EvidenceKind.AttendanceSelfie, jpeg);
        var att = TestData.Attendance(evidence: new[] { selfie });
        await s.Http.PostJson("api/v1/attendance", att);
        var ok = await s.Http.PutAsync($"api/v1/evidence/{selfie.EvidenceId}", TestData.Upload(selfie, OwnerType.Attendance, att.AttendanceId, jpeg));
        ok.EnsureSuccessStatusCode();
        // Close the owner transaction (Verified) and age the capture past the offload window.
        await f.ExecAsync("UPDATE dbo.AppAttendance SET VerificationStatus = 2 WHERE AttendanceID = @id", new { id = att.AttendanceId });
        await f.ExecAsync("UPDATE dbo.AppEvidence SET CapturedUtc = DATEADD(DAY, -30, SYSUTCDATETIME()) WHERE EvidenceID = @id", new { id = selfie.EvidenceId });
        var path = await f.ScalarAsync<string>("SELECT StoragePath FROM dbo.AppEvidence WHERE EvidenceID = @id", new { id = selfie.EvidenceId });
        return (selfie.EvidenceId, jpeg, path);
    }

    private Task<int> RunOffloadAsync() =>
        f.Factory.Services.GetRequiredService<RetentionService>().EvidenceOffloadAsync(CancellationToken.None);

    private Task<bool> ConfirmAsync(Guid id, string sha) =>
        f.ScalarAsync<bool>("EXEC dbo.usp_Archive_ConfirmArchived @EvidenceID=@id, @Sha256=@sha, @AgentId=@a",
            new { id, sha, a = "test-agent" });

    private Task<byte> StateAsync(Guid id) =>
        f.ScalarAsync<byte>("SELECT ArchiveState FROM dbo.AppEvidence WHERE EvidenceID = @id", new { id });

    [Fact]
    public async Task Offload_requires_enabled_and_office_confirmation()
    {
        var (id, _, path) = await ClosedSelfieAsync();
        var storage = f.Factory.Services.GetRequiredService<IEvidenceStorage>();
        await f.SetSettingAsync(SettingKeys.PhotoOffloadAfterDays, "7");

        // Disabled: nothing happens even though the file is old and closed.
        await f.SetSettingAsync(SettingKeys.PhotoOffloadEnabled, "false");
        Assert.Equal(0, await RunOffloadAsync());
        Assert.Equal(0, await StateAsync(id));

        // Enabled but NOT office-confirmed: still nothing (the hard guard).
        await f.SetSettingAsync(SettingKeys.PhotoOffloadEnabled, "true");
        Assert.Equal(0, await RunOffloadAsync());
        Assert.Equal(0, await StateAsync(id));
        Assert.True(storage.Exists(path), "the file must still be on the server before confirmation");

        // Confirm with the correct checksum, then offload removes the server file but keeps the row (state 2).
        var sha = await f.ScalarAsync<string>("SELECT RTRIM(StoredSha256) FROM dbo.AppEvidence WHERE EvidenceID = @id", new { id });
        Assert.True(await ConfirmAsync(id, sha));
        Assert.Equal(1, await StateAsync(id));

        Assert.Equal(1, await RunOffloadAsync());
        Assert.Equal(2, await StateAsync(id));
        Assert.False(storage.Exists(path), "the server copy must be deleted after offload");
        Assert.NotNull(await f.ScalarAsync<DateTime?>("SELECT OffloadedUtc FROM dbo.AppEvidence WHERE EvidenceID = @id", new { id }));
        // StoragePath is retained so the file can be restored to the same place.
        Assert.Equal(path, await f.ScalarAsync<string>("SELECT StoragePath FROM dbo.AppEvidence WHERE EvidenceID = @id", new { id }));

        await f.SetSettingAsync(SettingKeys.PhotoOffloadEnabled, "false");
    }

    [Fact]
    public async Task Confirm_rejects_checksum_mismatch()
    {
        var (id, _, _) = await ClosedSelfieAsync();
        Assert.False(await ConfirmAsync(id, new string('a', 64)));
        Assert.Equal(0, await StateAsync(id));
    }

    [Fact]
    public async Task Offloaded_photo_can_be_restored_from_the_office_copy()
    {
        var (id, bytes, path) = await ClosedSelfieAsync();
        var storage = f.Factory.Services.GetRequiredService<IEvidenceStorage>();
        await f.SetSettingAsync(SettingKeys.PhotoOffloadAfterDays, "7");
        await f.SetSettingAsync(SettingKeys.PhotoOffloadEnabled, "true");

        var sha = await f.ScalarAsync<string>("SELECT RTRIM(StoredSha256) FROM dbo.AppEvidence WHERE EvidenceID = @id", new { id });
        Assert.True(await ConfirmAsync(id, sha));
        Assert.Equal(1, await RunOffloadAsync());
        Assert.False(storage.Exists(path));

        // Admin asks for it back (portal action), then the agent pushes the archived bytes.
        await f.ExecAsync("EXEC dbo.usp_Archive_RequestRestore @EvidenceID=@id", new { id });
        Assert.Equal(3, await StateAsync(id));

        using var scope = f.Factory.Services.CreateScope();
        var archive = scope.ServiceProvider.GetRequiredService<ArchiveService>();
        using var ms = new MemoryStream(bytes, writable: false);
        var result = await archive.RestoreAsync(id, ms, CancellationToken.None);

        Assert.True(result.Restored, result.Reason);
        Assert.Equal(4, await StateAsync(id));
        Assert.True(storage.Exists(path), "the restored file must be back on the server");

        await f.SetSettingAsync(SettingKeys.PhotoOffloadEnabled, "false");
    }
}
