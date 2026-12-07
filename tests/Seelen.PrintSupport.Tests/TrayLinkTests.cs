using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Seelen.PrintSupport.App;
using Xunit;

namespace Seelen.PrintSupport.Tests;

public sealed class TrayLinkTests
{
    [Fact]
    public void BuildSessionPipeName_IncludesSidAndSessionId()
    {
        var sid = new SecurityIdentifier("S-1-5-21-100-200-300-1001");
        var name = TrayLink.BuildSessionPipeName(sid, sessionId: 7);

        Assert.Equal("Seelen.PrintSupport.Tray.S-1-5-21-100-200-300-1001.7", name);
    }

    [Fact]
    public void CreateSessionPipeSecurity_AllowsOnlyUserSidAndLocalSystem()
    {
        var userSid = new SecurityIdentifier("S-1-5-21-100-200-300-1001");
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        var security = TrayLink.CreateSessionPipeSecurity(userSid);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        Assert.Equal(2, rules.Count);
        Assert.Contains(rules, r => r.IdentityReference.Equals(userSid)
            && r.AccessControlType == AccessControlType.Allow
            && r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
        Assert.Contains(rules, r => r.IdentityReference.Equals(systemSid)
            && r.AccessControlType == AccessControlType.Allow
            && r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
    }
}
