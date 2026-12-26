using System.Text.RegularExpressions;
using Aiflow.Core;

namespace Aiflow.Service.Actions;

/// <summary>
/// How a message from the server gets its files. The node client sets the functions: it is made after the actions. They
/// belong to the command that runs now, and the commands run one by one.
/// </summary>
public sealed partial class RemoteFiles
{
    /// <summary>The largest file that the node takes.</summary>
    public const int MaxFile = Server.Chats.ChatLimits.MaxFile;

    /// <summary>The bytes of a file; null when it does not come before the time of the command is over.</summary>
    public Func<string, byte[]?> Fetch { get; set; } = _ => null;

    /// <summary>Tells the server that the file is saved. Never throws.</summary>
    public Action<string> Taken { get; set; } = _ => { };

    [GeneratedRegex(@"^Attached: (?<start>~|<project>)(?<rest>[/\\][^\r\n]*[^\s])", RegexOptions.Multiline)]
    private static partial Regex AttachedLine();

    /// <summary>
    /// The text with the full paths of its attached files: the page has them as <see cref="RemoteState"/> cleaned them, and
    /// the agent cannot open those. Only an existing file in <c>files</c> of a task of the project or in
    /// <paramref name="sessionFiles"/>/&lt;sid&gt; changes.
    /// </summary>
    public static string FullPaths(string text, Store store, string sessionFiles, string? home = null) =>
        AttachedLine().Replace(text, line =>
        {
            var start = line.Groups["start"].Value == "~"
                ? home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : store.Root;
            var path = RealPath.Pure(start + line.Groups["rest"].Value);
            return File.Exists(path)
                && (Within(path, store.Runs) is [_, "files", _] || Within(path, sessionFiles) is [_, _])
                    ? "Attached: " + path
                    : line.Value;
        });

    // the parts of the path below the folder, with links followed; null when it is not there
    private static string[]? Within(string path, string folder)
    {
        try
        {
            var (full, root) = (RealPath.Resolve(path), RealPath.Resolve(folder));
            return RealPath.InsideResolved(full, root) ? Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
