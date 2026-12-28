namespace Aiflow.Service.Lsp;

/// <summary>
/// Lazy LRU pool of <see cref="LspClient"/> instances keyed by <c>(serverId, resolvedRoot)</c>.
/// Evicts the least-recently-used server above <see cref="MaxServers"/> and shuts down all servers on dispose.
/// </summary>
public sealed class LspPool : IAsyncDisposable, IDisposable
{
    public const int DefaultMaxServers = 4;

    private readonly LspConfig _config;
    private readonly int _maxServers;
    private readonly Func<IReadOnlyList<string>, string, LspClient> _launcher;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<PoolKey, Entry> _entries = [];
    private long _clock;
    private int _disposed;

    public LspPool(LspConfig config, int maxServers = DefaultMaxServers, Func<IReadOnlyList<string>, string, LspClient>? launcher = null)
    {
        _config = config;
        _maxServers = Math.Max(1, maxServers);
        _launcher = launcher ?? ((cmd, root) => new LspClient(root, LspProcess.Start(cmd, root)));
    }

    /// <summary>Currently active pooled clients (snapshot).</summary>
    public IReadOnlyList<LspClient> ActiveClients()
    {
        _gate.Wait();
        try
        {
            return [.. _entries.Values.Where(e => e.Client.IsAlive).Select(e => e.Client)];
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Resolves the language server for <paramref name="filePath"/> inside <paramref name="cwd"/>,
    /// starting and initializing it lazily if not already pooled.
    /// </summary>
    public async Task<(LspClient? Client, string? FallbackMessage)> GetForFileAsync(string filePath, string cwd, CancellationToken ct = default)
    {
        var spec = _config.ForFile(filePath);
        if (spec is null)
        {
            var ext = Path.GetExtension(filePath);
            return (null, $"No language server configured for '{(string.IsNullOrEmpty(ext) ? Path.GetFileName(filePath) : ext)}'. Use ast-grep (sg) or rg instead.");
        }

        var root = LspConfig.ResolveRoot(filePath, cwd, spec);
        return await GetOrStartAsync(spec, root, ct).ConfigureAwait(false);
    }

    /// <summary>Gets or lazily starts the server for <paramref name="spec"/> at <paramref name="root"/>.</summary>
    public async Task<(LspClient? Client, string? FallbackMessage)> GetOrStartAsync(LspServerSpec spec, string root, CancellationToken ct = default)
    {
        var key = new PoolKey(spec.Id, NormalizePath(root));
        LspClient? evicted = null;
        Entry? existingEntry = null;
        Task<LspClient>? initTask = null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_entries.TryGetValue(key, out existingEntry))
            {
                if (existingEntry.InitTask.IsCompletedSuccessfully && !existingEntry.Client.IsAlive)
                {
                    _entries.Remove(key);
                    evicted = existingEntry.Client;
                    existingEntry = null;
                }
                else
                {
                    existingEntry.LastUsed = Interlocked.Increment(ref _clock);
                    initTask = existingEntry.InitTask;
                }
            }

            if (existingEntry is null)
            {
                var command = _config.ResolveCommand(spec);
                if (command is null)
                {
                    var tried = string.Join(", ", spec.Candidates.Where(c => c.Command.Count > 0).Select(c => c.Command[0]));
                    return (null, $"Language server for '{spec.Id}' is not installed (tried: {tried}). Use ast-grep (sg) or rg instead.");
                }

                if (_entries.Count >= _maxServers)
                {
                    var victim = _entries.OrderBy(p => p.Value.LastUsed).First();
                    _entries.Remove(victim.Key);
                    evicted = victim.Value.Client;
                }

                LspClient client;
                try
                {
                    client = _launcher(command, root);
                }
                catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    return (null, $"Failed to start '{spec.Id}' language server ({command[0]}): {e.Message}. Use ast-grep (sg) or rg instead.");
                }

                initTask = InitializeEntryAsync(key, client, ct);
                _entries[key] = new Entry(client, initTask, Interlocked.Increment(ref _clock));
            }
        }
        finally
        {
            _gate.Release();
        }

        if (evicted is not null)
        {
            await evicted.DisposeAsync().ConfigureAwait(false);
        }

        try
        {
            var ready = await initTask!.ConfigureAwait(false);
            return (ready, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            return (null, $"Language server '{spec.Id}' failed to initialize: {e.Message}. Use ast-grep (sg) or rg instead.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<LspClient> clients;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            clients = [.. _entries.Values.Select(e => e.Client)];
            _entries.Clear();
        }
        finally
        {
            _gate.Release();
        }

        await Task.WhenAll(clients.Select(c => c.DisposeAsync().AsTask())).ConfigureAwait(false);
        _gate.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<LspClient> clients;
        _gate.Wait();
        try
        {
            clients = [.. _entries.Values.Select(e => e.Client)];
            _entries.Clear();
        }
        finally
        {
            _gate.Release();
        }

        foreach (var client in clients)
        {
            client.Dispose();
        }

        _gate.Dispose();
    }

    private async Task<LspClient> InitializeEntryAsync(PoolKey key, LspClient client, CancellationToken ct)
    {
        try
        {
            using var initTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            initTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            await client.InitializeAsync(initTimeout.Token).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_entries.TryGetValue(key, out var entry) && ReferenceEquals(entry.Client, client))
                {
                    _entries.Remove(key);
                }
            }
            finally
            {
                _gate.Release();
            }

            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    }

    private sealed class Entry(LspClient client, Task<LspClient> initTask, long lastUsed)
    {
        public LspClient Client { get; } = client;

        public Task<LspClient> InitTask { get; } = initTask;

        public long LastUsed { get; set; } = lastUsed;
    }

    private readonly record struct PoolKey(string ServerId, string Root);
}
