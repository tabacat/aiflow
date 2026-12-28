using System.Text;
using Aiflow.Core.CliTools;

namespace Aiflow.Hooks;

/// <summary>
/// <c>aiflow git-hook &lt;name&gt;</c>: hidden fast-path git hook handlers used by non-Claude aiflow sessions.
/// Always exits 0 so a hook error never blocks a commit.
/// </summary>
public static class GitHookCommand
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>Runs the git hook named by <paramref name="args"/>; always returns 0.</summary>
    public static int Run(IReadOnlyList<string> args, Func<string, string?>? getEnv = null)
    {
        try
        {
            if (args.Count < 2 || args[0] != "prepare-commit-msg")
            {
                return 0;
            }

            var env = getEnv ?? Environment.GetEnvironmentVariable;
            if (env(CoAuthor.SkipEnvVariable) == "1")
            {
                return 0;
            }

            var source = args.Count >= 3 ? args[2] : string.Empty;
            if (string.Equals(source, "merge", StringComparison.Ordinal))
            {
                return 0;
            }

            var coAuthor = env(CoAuthor.EnvVariable);
            var msgFile = args[1];
            if (string.IsNullOrWhiteSpace(coAuthor) || string.IsNullOrWhiteSpace(msgFile) || !File.Exists(msgFile))
            {
                return 0;
            }

            var text = File.ReadAllText(msgFile, Utf8NoBom);
            var updated = CoAuthor.AppendTrailer(text, coAuthor);
            if (!string.Equals(updated, text, StringComparison.Ordinal))
            {
                File.WriteAllText(msgFile, updated, Utf8NoBom);
            }
        }
#pragma warning disable CA1031 // a git hook helper must be fail-safe and never block a commit
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        return 0;
    }
}
