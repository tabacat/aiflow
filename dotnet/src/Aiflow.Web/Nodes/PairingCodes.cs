using System.Diagnostics.CodeAnalysis;

namespace Aiflow.Server.Nodes;

/// <summary>
/// The one-time codes of the server, only in memory: at most <see cref="MaxLive"/> unused ones, 10 minutes each. A used code
/// is kept until its end, so that a node that lost the answer gets it again. The code itself is not kept.
/// </summary>
public sealed class PairingCodes(TimeProvider time)
{
    public const int MaxLive = 10;

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Pairing> _pairings = new(StringComparer.Ordinal);

    /// <summary>A new code of the user; false when <see cref="MaxLive"/> codes wait already.</summary>
    public bool TryCreate(string user, [NotNullWhen(true)] out string? code, [NotNullWhen(true)] out Pairing? pairing)
    {
        lock (_lock)
        {
            PurgeLocked();
            if (_pairings.Values.Count(p => p.NodeId is null) >= MaxLive)
            {
                (code, pairing) = (null, null);
                return false;
            }

            code = PairingCode.New();
            pairing = new Pairing(PairingCode.Derive(code), user, time.GetUtcNow() + Lifetime);
            _pairings[pairing.Secret.Id] = pairing;
            return true;
        }
    }

    /// <summary>The pairing of an id that still counts, or <c>null</c>.</summary>
    public Pairing? Find(string? id)
    {
        lock (_lock)
        {
            return FindLocked(id) is { Burnt: false } pairing ? pairing : null;
        }
    }

    /// <summary>The state for the panel: <c>waiting</c>, <c>used</c> with the node, or <c>expired</c> (also burnt or unknown).</summary>
    public (string Status, string? NodeId) StatusOf(string id)
    {
        lock (_lock)
        {
            return FindLocked(id) switch
            {
                { NodeId: { } node } => ("used", node),
                { Burnt: false } => ("waiting", null),
                _ => ("expired", null),
            };
        }
    }

    /// <summary>The code belongs to this node from now on.</summary>
    public void Use(Pairing pairing, string nodeId)
    {
        lock (_lock)
        {
            pairing.NodeId = nodeId;
        }
    }

    /// <summary>Somebody tried the id without the code: nobody can use it any more.</summary>
    public void Burn(Pairing pairing)
    {
        lock (_lock)
        {
            pairing.Burnt = true;
            if (pairing.NodeId is null)
            {
                _pairings.Remove(pairing.Secret.Id);
            }
        }
    }

    public void Purge()
    {
        lock (_lock)
        {
            PurgeLocked();
        }
    }

    private Pairing? FindLocked(string? id) =>
        id is not null && _pairings.TryGetValue(id, out var pairing) && pairing.ExpiresAt > time.GetUtcNow() ? pairing : null;

    private void PurgeLocked()
    {
        var now = time.GetUtcNow();
        foreach (var id in _pairings.Where(p => p.Value.ExpiresAt <= now).Select(p => p.Key).ToList())
        {
            _pairings.Remove(id);
        }
    }

    /// <summary>One code: who made it, until when it counts, and the node that used it.</summary>
    public sealed class Pairing(PairingSecret secret, string user, DateTimeOffset expiresAt)
    {
        public PairingSecret Secret { get; } = secret;

        public string User { get; } = user;

        public DateTimeOffset ExpiresAt { get; } = expiresAt;

        public string? NodeId { get; internal set; }

        public bool Burnt { get; internal set; }
    }
}
