using System.Diagnostics.CodeAnalysis;
using Aiflow.Server.Nodes;
using Aiflow.Server.State;

namespace Aiflow.Server.Chats;

/// <summary>
/// The files of chat messages on their way to a node: <c>&lt;DataDir&gt;/files/&lt;node&gt;/&lt;project&gt;/&lt;id&gt;</c>. The
/// path says whose a file is, and its time says how long it stays (<see cref="ChatLimits.FileTerm"/>). A name is never
/// here: it goes only in the command. The files are on the disk, so that a restart of the hub does not lose them.
/// </summary>
public sealed class ChatFiles(string dataDir, TimeProvider time, ChatLimits limits, ILogger<ChatFiles> logger)
{
    private readonly string _root = Path.Combine(dataDir, "files");

    // Every look at the folders and every change of them holds it: a file that goes in the middle of a scan would throw.
    // Only the bytes of a file are read without it.
    private readonly Lock _lock = new();

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Keeps the bytes for the project → the id of the file; null when the store has no room.</summary>
    public string? Save(string nodeId, string project, byte[] data)
    {
        var id = NodeKey.NewSecret();
        if (PathOf(nodeId, project, id) is not { } path)
        {
            throw new ArgumentException("not a node and a project");
        }

        lock (_lock)
        {
            Purge();
            if (All().Sum(f => f.Length) + data.LongLength > limits.MaxStored)
            {
                return null;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, data);
                File.SetLastWriteTimeUtc(path, Now);
                return id;
            }
            catch (IOException e)
            {
                logger.LogWarning(e, "A chat file was not stored");
                Delete(path);
                return null;
            }
        }
    }

    /// <summary>
    /// The files stay for a whole term from now on; false when one of them is not there for this project, and then
    /// nothing changes.
    /// </summary>
    public bool Renew(string nodeId, string project, IReadOnlyList<string> ids)
    {
        lock (_lock)
        {
            var paths = ids.Select(id => PathOf(nodeId, project, id)).ToList();
            if (!paths.TrueForAll(Live))
            {
                return false;
            }

            paths.ForEach(path => File.SetLastWriteTimeUtc(path!, Now));
            return true;
        }
    }

    /// <summary>The bytes of a file of this node, in any of its projects; null when there is none. The file stays.</summary>
    public async Task<byte[]?> ReadAsync(string nodeId, string id, CancellationToken ct = default)
    {
        string? path;
        lock (_lock)
        {
            path = Find(nodeId, id);
            if (!Live(path))
            {
                return null;
            }
        }

        try
        {
            return await File.ReadAllBytesAsync(path, ct);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null; // removed since the look
        }
    }

    /// <summary>The node has saved the file: it goes. Nothing happens when it is gone already or of another node.</summary>
    public void Taken(string nodeId, string id)
    {
        lock (_lock)
        {
            if (Find(nodeId, id) is { } path)
            {
                Delete(path);
            }
        }
    }

    /// <summary>The command of these files is final.</summary>
    public void Remove(string nodeId, string project, IEnumerable<string> ids)
    {
        lock (_lock)
        {
            foreach (var path in ids.Select(id => PathOf(nodeId, project, id)).OfType<string>())
            {
                Delete(path);
            }
        }
    }

    /// <summary>The node is revoked: all its files go.</summary>
    public void RemoveNode(string nodeId)
    {
        if (!NodeDtos.IsId43(nodeId))
        {
            return;
        }

        lock (_lock)
        {
            foreach (var file in FilesIn(Path.Combine(_root, nodeId)))
            {
                Delete(file.FullName);
            }

            RemoveEmpty();
        }
    }

    /// <summary>Removes the files past their term and the folders that are empty after that.</summary>
    public void Purge()
    {
        lock (_lock)
        {
            foreach (var file in All().Where(f => !Live(f.FullName)).ToList())
            {
                Delete(file.FullName);
            }

            RemoveEmpty();
        }
    }

    // the parts come from requests: only their exact forms become a path
    private string? PathOf(string nodeId, string project, string id) =>
        NodeDtos.IsId43(nodeId) && SnapshotReader.ProjectKey().IsMatch(project) && NodeDtos.IsId43(id)
            ? Path.Combine(_root, nodeId, project, id)
            : null;

    private string? Find(string nodeId, string id)
    {
        var node = Path.Combine(_root, nodeId);
        return NodeDtos.IsId43(nodeId) && NodeDtos.IsId43(id) && Directory.Exists(node)
            ? Directory.GetDirectories(node).Select(project => Path.Combine(project, id)).FirstOrDefault(File.Exists)
            : null;
    }

    private bool Live([NotNullWhen(true)] string? path) => File.Exists(path) && File.GetLastWriteTimeUtc(path) + limits.FileTerm > Now;

    private IEnumerable<FileInfo> All() => FilesIn(_root);

    private static IEnumerable<FileInfo> FilesIn(string folder) =>
        Directory.Exists(folder) ? new DirectoryInfo(folder).GetFiles("*", SearchOption.AllDirectories) : [];

    private void RemoveEmpty()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        foreach (var folder in Directory.GetDirectories(_root, "*", SearchOption.AllDirectories).OrderByDescending(f => f.Length))
        {
            if (!Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
    }

    // a file that cannot go now goes with a later cleanup
    private void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (e is not DirectoryNotFoundException)
            {
                logger.LogWarning(e, "A chat file was not removed");
            }
        }
    }
}
