using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Aiflow.Tools;

/// <summary>Lightweight connectivity check for deciding whether a failed or hung session should wait for network.</summary>
public interface INetworkProbe
{
    /// <summary>Returns <see langword="true"/> when internet connectivity appears available.</summary>
    bool IsOnline();
}

/// <summary>
/// Checks OS network availability and performs a short-timeout TCP connect to well-known HTTPS endpoints,
/// caching the result briefly to avoid repeated probes within a single dispatcher pass.
/// </summary>
public sealed class NetworkProbe : INetworkProbe
{
    private static readonly (string Host, int Port)[] Endpoints =
    [
        ("1.1.1.1", 443),
        ("8.8.8.8", 443),
    ];

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(15);

    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private bool _cachedOnline;
    private int _version;

    public NetworkProbe(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    public static NetworkProbe Default { get; } = new();

    /// <summary>Clears the cached probe result so the next <see cref="IsOnline"/> call checks immediately.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _version++;
            _cachedAt = DateTimeOffset.MinValue;
        }
    }

    public bool IsOnline()
    {
        var now = _clock.GetUtcNow();
        int version;
        lock (_gate)
        {
            if (_cachedAt != DateTimeOffset.MinValue && now - _cachedAt < CacheTtl)
            {
                return _cachedOnline;
            }

            version = _version;
        }

        var online = Probe();
        lock (_gate)
        {
            if (_version == version)
            {
                _cachedAt = _clock.GetUtcNow();
                _cachedOnline = online;
            }
        }

        return online;
    }

    private static bool Probe()
    {
        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                return false;
            }
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException)
        {
            // fall through to TCP probe
        }

        foreach (var (host, port) in Endpoints)
        {
            if (CanConnect(host, port))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanConnect(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(ConnectTimeout);
            client.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult();
            return client.Connected;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }
}
