using Seelen.PrintSupport.Core.Settings;
using Xunit;

namespace Seelen.PrintSupport.Tests;

public sealed class SeelenPolicyStoreTests
{
    private sealed class FakePolicyReader : IPolicyReader
    {
        public Dictionary<(SettingSource Scope, string Key), object> Values { get; } = [];

        public object? ReadValue(SettingSource scope, string valueName)
            => Values.TryGetValue((scope, valueName), out var v) ? v : null;
    }

    [Fact]
    public void Resolve_MachinePolicyOverridesUserPolicyAndUser()
    {
        var reader = new FakePolicyReader();
        reader.Values[(SettingSource.UserPolicy, SettingKeys.PdfA)] = 0;
        reader.Values[(SettingSource.MachinePolicy, SettingKeys.PdfA)] = 1;
        reader.Values[(SettingSource.UserPolicy, SettingKeys.PdfALevel)] = (int)PdfALevel.PdfA3b;

        var user = new SeelenSettings(PdfA: false, PdfALevel: PdfALevel.PdfA2b, AutoRoute: false);
        var userSources = new Dictionary<string, SettingSource>
        {
            [SettingKeys.PdfA] = SettingSource.User,
            [SettingKeys.PdfALevel] = SettingSource.User,
            [SettingKeys.AutoRoute] = SettingSource.User,
        };

        var effective = SeelenPolicyStore.Resolve(user, userSources, reader);

        Assert.True(effective.HasPolicies);
        Assert.True(effective.Values.PdfA);
        Assert.Equal(SettingSource.MachinePolicy, effective.Sources[SettingKeys.PdfA]);
        Assert.True(effective.IsLocked(SettingKeys.PdfA));

        Assert.Equal(PdfALevel.PdfA3b, effective.Values.PdfALevel);
        Assert.Equal(SettingSource.UserPolicy, effective.Sources[SettingKeys.PdfALevel]);
        Assert.True(effective.IsLocked(SettingKeys.PdfALevel));

        Assert.False(effective.Values.AutoRoute);
        Assert.Equal(SettingSource.User, effective.Sources[SettingKeys.AutoRoute]);
        Assert.False(effective.IsLocked(SettingKeys.AutoRoute));
    }

    [Fact]
    public void Resolve_WorkspaceFolderExpandsSafeUserEnvVars()
    {
        var reader = new FakePolicyReader();
        reader.Values[(SettingSource.MachinePolicy, SettingKeys.WorkspaceFolder)] = @"%USERPROFILE%\PrintedPdfs\%USERNAME%";

        var effective = SeelenPolicyStore.Resolve(new SeelenSettings(), reader: reader);

        Assert.True(effective.IsLocked(SettingKeys.WorkspaceFolder));
        Assert.DoesNotContain("%USERPROFILE%", effective.Values.WorkspaceFolder);
        Assert.DoesNotContain("%USERNAME%", effective.Values.WorkspaceFolder);
        Assert.EndsWith(Environment.UserName, effective.Values.WorkspaceFolder);
    }

    [Fact]
    public void Resolve_InvalidPolicyValuesAreIgnoredSafely()
    {
        var reader = new FakePolicyReader();
        reader.Values[(SettingSource.MachinePolicy, SettingKeys.PdfALevel)] = 999;
        reader.Values[(SettingSource.MachinePolicy, SettingKeys.MaxPayloadBytes)] = -10;

        var user = new SeelenSettings(PdfALevel: PdfALevel.PdfA2u, MaxPayloadBytes: 1024);
        var effective = SeelenPolicyStore.Resolve(user, reader: reader);

        Assert.False(effective.HasPolicies);
        Assert.Equal(PdfALevel.PdfA2u, effective.Values.PdfALevel);
        Assert.Equal(1024, effective.Values.MaxPayloadBytes);
    }

    [Fact]
    public void Resolve_DisableLocalIppServer_EnforcedByMachinePolicy()
    {
        var reader = new FakePolicyReader();
        reader.Values[(SettingSource.MachinePolicy, SettingKeys.DisableLocalIppServer)] = 1;

        var user = new SeelenSettings(DisableLocalIppServer: false);
        var effective = SeelenPolicyStore.Resolve(user, reader: reader);

        Assert.True(effective.Values.DisableLocalIppServer);
        Assert.True(effective.IsLocked(SettingKeys.DisableLocalIppServer));
        Assert.Equal(SettingSource.MachinePolicy, effective.Sources[SettingKeys.DisableLocalIppServer]);
    }
}
