using System.Net;
using System.Net.Sockets;
using System.Text;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Settings;
using Xunit;

namespace Seelen.PrintSupport.Tests;

public sealed class EnterpriseLoggingTests
{
    private sealed class FakePolicyReader : IPolicyReader
    {
        public Dictionary<(SettingSource Scope, string Key), object> Values { get; } = [];
        public object? ReadValue(SettingSource scope, string valueName)
            => Values.TryGetValue((scope, valueName), out var v) ? v : null;
    }

    [Fact]
    public void FileLog_RollingRetention_KeepsBoundedArchivesAndFiltersLevels()
    {
        using var dir = new TempDir("SeelenRoll_");
        var logPath = Path.Combine(dir.Path, "diagnostics.log");

        // Debug must be filtered when minimumLevelOverride is Info; Audit always passes
        FileLog.WriteTo(logPath, LogLevel.Debug, "hidden-debug", maxBytes: 100, maxArchives: 2, minimumLevelOverride: LogLevel.Info);
        Assert.False(File.Exists(logPath));

        FileLog.WriteTo(logPath, LogLevel.Audit, "audit-1 " + new string('X', 110), maxBytes: 100, maxArchives: 2, minimumLevelOverride: LogLevel.Error);
        FileLog.WriteTo(logPath, LogLevel.Warn, "warn-2 " + new string('Y', 110), maxBytes: 100, maxArchives: 2, minimumLevelOverride: LogLevel.Info);
        FileLog.WriteTo(logPath, LogLevel.Info, "info-3", maxBytes: 100, maxArchives: 2, minimumLevelOverride: LogLevel.Info);

        Assert.True(File.Exists(logPath));
        Assert.True(File.Exists(logPath + ".1"));
        Assert.True(File.Exists(logPath + ".2"));
        Assert.False(File.Exists(logPath + ".3"));
        Assert.Contains("[INFO]", File.ReadAllText(logPath));
        Assert.Contains("[WARN]", File.ReadAllText(logPath + ".1"));
        Assert.Contains("[AUDIT]", File.ReadAllText(logPath + ".2"));
    }

    [Fact]
    public void SyslogClient_FormatRfc5424_FollowsStandard()
    {
        var ts = new DateTimeOffset(2026, 12, 6, 21, 45, 0, 123, TimeSpan.Zero);
        var msg = SyslogClient.FormatRfc5424(LogLevel.Audit, "JOB_SUCCEEDED", "{\"jobId\":\"abc\"}", ts, "WS-MUNI-01");

        // Facility local0 (16) * 8 + Severity Notice (5) = 133
        Assert.StartsWith("<133>1 2026-12-06T21:45:00.123Z WS-MUNI-01 Seelen.PrintSupport ", msg);
        Assert.EndsWith(" JOB_SUCCEEDED - {\"jobId\":\"abc\"}", msg);
    }

    [Fact]
    public async Task SyslogClient_SendAsync_DeliversOctetCountedFrameAndFailsOpen()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var acceptTask = listener.AcceptTcpClientAsync();
        var msg = SyslogClient.FormatRfc5424(LogLevel.Audit, "JOB_SUCCEEDED", "{\"ok\":true}", hostName: "TESTHOST");
        var sent = await SyslogClient.SendAsync("127.0.0.1", port, useTls: false, msg);

        Assert.True(sent);
        using var serverClient = await acceptTask;
        using var reader = new StreamReader(serverClient.GetStream(), Encoding.UTF8);
        var received = await reader.ReadToEndAsync();
        Assert.Equal($"{Encoding.UTF8.GetByteCount(msg)} {msg}", received);

        listener.Stop();
        // Fail-open when collector is unreachable
        var failed = await SyslogClient.SendAsync("127.0.0.1", port, useTls: false, msg);
        Assert.False(failed);
    }

    [Fact]
    public async Task EndToEnd_JobIdAndProvenanceFlowFromPendingStoreToSyslog()
    {
        using var dir = new TempDir("SeelenE2ELog_");
        var pendingDir = Path.Combine(dir.Path, "pending");
        var stagingDir = Path.Combine(dir.Path, "staging");
        Directory.CreateDirectory(stagingDir);
        var stagedFile = Path.Combine(stagingDir, "doc.pdf");
        await File.WriteAllBytesAsync(stagedFile, TestData.CreatePdf(3));
        var sealedStaged = await Seelen.PrintSupport.Core.Workflow.PdfStager.SealPdfAsync(stagedFile, CancellationToken.None);

        var enqueued = Seelen.PrintSupport.Core.Workflow.PendingSaveStore.Enqueue(
            sealedStaged, pendingDir, note: null,
            new Seelen.PrintSupport.Core.Workflow.PendingJobInfo("job-e2e-123", "application/oxps", sealedStaged.Sha256Hex));
        var claimed = Seelen.PrintSupport.Core.Workflow.PendingSaveStore.TryClaim(pendingDir)!;

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptTask = listener.AcceptTcpClientAsync();

        var outDir = Path.Combine(dir.Path, "out");
        var profileStore = new Seelen.PrintSupport.Core.Profiles.FileProfileStore(Path.Combine(dir.Path, "profiles.json"));
        var prof = Seelen.PrintSupport.Core.Profiles.PrintProfile.CreateDefault("Auto") with
        {
            Id = "auto-e2e",
            IsBuiltIn = false,
            Save = new Seelen.PrintSupport.Core.Profiles.SaveProfileOptions(ShowProgress: false, SkipDetailsWindow: true, FileNameTemplate: "final"),
            AutoSave = new Seelen.PrintSupport.Core.Profiles.AutoSaveProfileOptions(Enabled: true, UniqueFilenamesOnly: false, TargetFolderTemplate: outDir),
            Pdf = new Seelen.PrintSupport.Core.Profiles.PdfGeneralOptions(PdfA: false),
        };
        profileStore.Save(new Seelen.PrintSupport.Core.Profiles.PrintProfileSet("auto-e2e", [Seelen.PrintSupport.Core.Profiles.PrintProfile.CreateDefault(), Seelen.PrintSupport.Core.Profiles.PrintProfile.CreatePdfA2b(), prof]));

        var outcome = await Seelen.PrintSupport.App.SaveCoordinator.SaveAsync(
            new NullPrompter(),
            "Doc",
            claimed,
            CancellationToken.None,
            settingsStore: new MemSettings(new SeelenSettings(ApplyMetadata: false, SyslogEnabled: true, SyslogHost: "127.0.0.1", SyslogPort: port, SyslogUseTls: false)),
            profileStore: profileStore);

        Assert.True(outcome.Saved);
        using var serverClient = await acceptTask;
        using var reader = new StreamReader(serverClient.GetStream(), Encoding.UTF8);
        var received = await reader.ReadToEndAsync();
        Assert.Contains("JOB_SUCCEEDED", received);
        Assert.Contains("\"jobId\":\"job-e2e-123\"", received);
        Assert.Contains("\"inputFormat\":\"application/oxps\"", received);
        Assert.Contains("\"pageCount\":3", received);
        Assert.Contains("\"outputSha256\":\"", received);
    }

    private sealed class NullPrompter : Seelen.PrintSupport.Core.Workflow.ISaveLocationPrompter
    {
        public ValueTask<Seelen.PrintSupport.Core.Workflow.SaveDestination?> PromptAsync(string suggestedFileName, CancellationToken ct)
            => ValueTask.FromResult<Seelen.PrintSupport.Core.Workflow.SaveDestination?>(null);
    }

    [Fact]
    public void SeelenPolicyStore_ResolvesSyslogAndLogLevelFromGpo()
    {
        var reader = new FakePolicyReader();
        reader.Values[(SettingSource.MachinePolicy, SettingKeys.LogLevel)] = (int)LogLevel.Warn;
        reader.Values[(SettingSource.MachinePolicy, SettingKeys.SyslogEnabled)] = 1;
        reader.Values[(SettingSource.MachinePolicy, SettingKeys.SyslogHost)] = "log360.municipio.local";
        reader.Values[(SettingSource.MachinePolicy, SettingKeys.SyslogPort)] = 6514;
        reader.Values[(SettingSource.MachinePolicy, SettingKeys.SyslogUseTls)] = 1;

        var effective = SeelenPolicyStore.Resolve(new SeelenSettings(), reader: reader);

        Assert.Equal(LogLevel.Warn, effective.Values.LogLevel);
        Assert.True(effective.Values.SyslogEnabled);
        Assert.Equal("log360.municipio.local", effective.Values.SyslogHost);
        Assert.Equal(6514, effective.Values.SyslogPort);
        Assert.True(effective.Values.SyslogUseTls);
    }

    [Fact]
    public void SyslogClient_FormatRfc5424_SanitizesHeaderTokens()
    {
        var msg = SyslogClient.FormatRfc5424(
            LogLevel.Audit,
            "JOB\r\nFAKE",
            "{}",
            hostName: "HOST\nNAME 01");

        Assert.DoesNotContain('\r', msg);
        Assert.DoesNotContain('\n', msg);
        Assert.Contains(" HOST_NAME_01 Seelen.PrintSupport ", msg);
        Assert.Contains(" JOB__FAKE - {}", msg);
    }
}
