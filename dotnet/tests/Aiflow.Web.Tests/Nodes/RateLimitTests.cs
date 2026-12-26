using System.Net;
using Aiflow.Server.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Aiflow.Server.Tests.Nodes;

public sealed class RateLimitTests : IDisposable
{
    private readonly NodeTestHost _host = new(configure: b => b.ConfigureTestServices(
        s => s.AddTransient<IStartupFilter, IpOfTheHeader>()));

    public void Dispose() => _host.Dispose();

    /// <summary>A node client whose requests come from <paramref name="ip"/>.</summary>
    private HttpClient From(string ip)
    {
        var client = _host.App.CreateClient();
        client.DefaultRequestHeaders.Add(NodeProtocol.VersionHeader, "2");
        client.DefaultRequestHeaders.Add(IpOfTheHeader.Name, ip);
        return client;
    }

    private async Task<Dictionary<string, HttpStatusCode>> LastOfAsync(string path, object body, int count, params string[] ips)
    {
        var output = new Dictionary<string, HttpStatusCode>();
        foreach (var ip in ips)
        {
            using var client = From(ip);
            for (var i = 0; i < count; i++)
            {
                output[ip] = (await _host.PostAsync(path, body, client)).Status;
            }
        }

        return output;
    }

    /// <summary>A request with the right form: the code or the node is unknown.</summary>
    private object Body(TestNode node, string path)
    {
        if (path == "/pair")
        {
            return node.PairRequest(PairingCode.New());
        }

        using var ephemeral = NodeHandshake.NewEphemeral();
        return node.SessionRequest(ephemeral, _host.Server.Id);
    }

    private static void AssertLimited(Reply reply)
    {
        Assert.Equal((HttpStatusCode.TooManyRequests, "rate_limited"), (reply.Status, reply.Error));
        ProtocolSchemas.AssertValid("error", reply.Body);
        Assert.NotNull(reply.Response.Headers.RetryAfter);
    }

    [Theory]
    [InlineData("/pair", NodeRateLimits.PairPolicy)]
    [InlineData("/session", NodeRateLimits.SessionPolicy)]
    public async Task The_limit_of_a_node_is_counted_for_each_address(string path, string policy)
    {
        using var node = new TestNode();
        var body = Body(node, path);
        var limit = NodeRateLimits.PerNode[policy];

        // the first address is over its limit, twice; the second one is not
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LastOfAsync(path, body, limit + 2, "203.0.113.7"))["203.0.113.7"]);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await LastOfAsync(path, body, limit, "203.0.113.8"))["203.0.113.8"]);
        Assert.Equal("203.0.113.7", Assert.Single(_host.Audit("node.rate_limited")).Ip);

        // the second one has its own limit and its own audit entry
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LastOfAsync(path, body, 2, "203.0.113.8"))["203.0.113.8"]);
        Assert.Equal(["203.0.113.7", "203.0.113.8"], _host.Audit("node.rate_limited").Select(a => a.Ip));
        Assert.All(_host.Audit("node.rate_limited"), a => Assert.Equal("node:" + node.NodeId, a.Actor));
    }

    /// <summary>Takes the client address from a header of the request.</summary>
    private sealed class IpOfTheHeader : IStartupFilter
    {
        public const string Name = "X-Test-Ip";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, n) =>
            {
                if (IPAddress.TryParse(context.Request.Headers[Name].ToString(), out var ip))
                {
                    context.Connection.RemoteIpAddress = ip;
                }

                return n(context);
            });
            next(app);
        };
    }

    [Theory]
    [InlineData("/pair", NodeRateLimits.PairPolicy)]
    [InlineData("/session", NodeRateLimits.SessionPolicy)]
    public async Task Requests_of_many_nodes_from_one_address_are_limited(string path, string policy)
    {
        async Task<Reply> SendAsync()
        {
            using var node = new TestNode();
            return await _host.PostAsync(path, Body(node, path));
        }

        for (var i = 0; i < NodeRateLimits.PerIp[policy]; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await SendAsync()).Status);
        }

        AssertLimited(await SendAsync());
        AssertLimited(await SendAsync());
        Assert.Single(_host.Audit("node.rate_limited"));
    }

    [Fact]
    public async Task Limit_of_a_node_lasts_one_minute()
    {
        using var node = new TestNode();
        await _host.ConnectAsync(node);
        for (var i = 0; i < NodeRateLimits.PerNode[NodeRateLimits.SessionPolicy]; i++)
        {
            await _host.OpenSessionAsync(node);
        }

        AssertLimited(await _host.SessionAsync(node));

        _host.Time.Advance(NodeRateLimits.Window);
        await _host.OpenSessionAsync(node);
    }
}
