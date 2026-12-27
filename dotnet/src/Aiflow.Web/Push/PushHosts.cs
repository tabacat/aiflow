namespace Aiflow.Server.Push;

/// <summary>
/// The push services that the server may call (<c>Aiflow:PushHosts</c>). The address of a subscription comes from a browser:
/// without this list a user could make the server call any address of its network.
/// </summary>
public sealed class PushHosts
{
    public const string Default = "fcm.googleapis.com,updates.push.services.mozilla.com";

    private readonly HashSet<string> _hosts;

    private PushHosts(HashSet<string> hosts) => _hosts = hosts;

    /// <summary>Exact host names, separated by commas; a blank value means the default. Anything else stops the start.</summary>
    public static PushHosts Parse(string? value)
    {
        var hosts = (string.IsNullOrWhiteSpace(value) ? Default : value)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return hosts.FirstOrDefault(h => Uri.CheckHostName(h) != UriHostNameType.Dns) is { } bad
            ? throw new InvalidOperationException($"Aiflow:PushHosts '{bad}' must be a host name without scheme, port, path or '*'.")
            : new PushHosts(hosts);
    }

    /// <summary>The address when it has the form of a push service: https, the default port, no user.</summary>
    public static Uri? AddressOf(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 && uri.UserInfo.Length == 0
            ? uri
            : null;

    public bool Allows(Uri address) => _hosts.Contains(address.IdnHost);
}
