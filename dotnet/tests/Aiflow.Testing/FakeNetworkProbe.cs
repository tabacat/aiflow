using Aiflow.Tools;

namespace Aiflow.Testing;

/// <summary>Controllable <see cref="INetworkProbe"/> for tests; defaults to online so tests never hit the network.</summary>
public sealed class FakeNetworkProbe(bool online = true) : INetworkProbe
{
    public bool Online { get; set; } = online;

    public int Checks { get; private set; }

    public bool IsOnline()
    {
        Checks++;
        return Online;
    }
}
