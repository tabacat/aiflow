using System.Net;
using Aiflow.Server.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Aiflow.Server.Tests.Nodes;

public sealed class CleanupTests : IDisposable
{
    private readonly NodeTestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task Cleanup_keeps_live_codes_and_sessions_and_drops_the_old_ones()
    {
        using var node = new TestNode();
        var cleanup = _host.App.Services.GetRequiredService<NodeCleanupService>();
        var old = await _host.ApprovedTokenAsync(node);
        _host.Time.Advance(TimeSpan.FromMinutes(59));
        var code = _host.NewCode();
        var id = PairingCode.Derive(code).Id;
        var live = await _host.OpenSessionAsync(node);

        await cleanup.RunOnceAsync();

        Assert.Equal(HttpStatusCode.OK, (await _host.PingAsync(old)).Status);
        _host.Time.Advance(TimeSpan.FromMinutes(1));
        await cleanup.RunOnceAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.PingAsync(old)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _host.PingAsync(live)).Status);
        Assert.NotNull(_host.Codes.Find(id));

        _host.Time.Advance(PairingCodes.Lifetime);
        await cleanup.RunOnceAsync();
        Assert.Null(_host.Codes.Find(id));
        Assert.Equal("approved", _host.WithDb(db => db.Nodes.Single().Status));
    }
}
