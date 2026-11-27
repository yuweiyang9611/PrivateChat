using PrivateChat.Agent.Service;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

public class SecureSessionRecordTests
{
    [Fact]
    public void Consent_requires_the_same_session_mode_boot_and_unexpired_window()
    {
        var now = DateTimeOffset.UtcNow;
        var request = new AgentSessionRequest(Guid.NewGuid(), "家人", RemoteSessionMode.Control, RemoteConsentType.Prompt, now, true, 30);
        var record = new LocalConsentRecord(request.SessionId, request.Mode, now, LocalConsentRecord.CurrentBoot);
        Assert.True(record.Matches(request, now.AddSeconds(1)));
        Assert.False(record.Matches(request, now.AddSeconds(31)));
        Assert.False(record.Matches(request, now.AddSeconds(-1)));
        Assert.False(record.Matches(request with { SessionId = Guid.NewGuid() }, now));
        Assert.False(record.Matches(request with { Mode = RemoteSessionMode.View }, now));
        Assert.False((record with { BootTime = record.BootTime - 1 }).Matches(request, now));
    }

    [Fact]
    public void Audit_text_and_sequence_reject_injection_and_late_notifications()
    {
        Assert.Equal("人％1％％n", AuditFields.Controller("人\r\n%1%%n"));
        Assert.Equal(new string('a', 63), AuditFields.Controller(new string('a', 63) + "🙂"));
        Assert.True(AuditFields.Next(-1, 0));
        Assert.False(AuditFields.Next(-1, int.MaxValue));
        Assert.False(AuditFields.Next(1, 1));
        Assert.True(AuditFields.Next(1, 2));
    }
}
