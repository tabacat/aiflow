using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core.CliTools;

namespace Aiflow.Tools.Sessions;

/// <summary>
/// Manages the per-home git hooks directory (<c>&lt;home&gt;/git-hooks/</c>) and session environment variables that
/// inject <c>Co-Authored-By:</c> trailers for non-Claude aiflow sessions while forwarding all client-side repository
/// and global git hooks without modifying the repository.
/// </summary>
public static class GitCoAuthorHooks
{
    /// <summary>
    /// All documented client-side git hooks to forward. Excludes <c>fsmonitor-watchman</c> (whose mere presence enables
    /// an fsmonitor hook) and server-side receive hooks.
    /// </summary>
    public static readonly IReadOnlyList<string> ClientHooks =
    [
        "applypatch-msg",
        "pre-applypatch",
        "post-applypatch",
        "pre-commit",
        "pre-merge-commit",
        "prepare-commit-msg",
        "commit-msg",
        "post-commit",
        "pre-rebase",
        "post-checkout",
        "post-merge",
        "pre-push",
        "post-rewrite",
        "sendemail-validate",
        "pre-auto-gc",
        "post-index-change",
        "reference-transaction",
        "push-to-checkout",
        "p4-changelist",
        "p4-prepare-changelist",
        "p4-post-changelist",
        "p4-pre-submit",
    ];

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>The directory holding aiflow's forwarding git hook shims for <paramref name="home"/>.</summary>
    public static string HooksDir(string home) => Path.Combine(home, "git-hooks");

    /// <summary>
    /// Ensures all client-side forwarding shims and the <c>prepare-commit-msg</c> hook exist in
    /// <see cref="HooksDir"/> with LF line endings and executable permissions on Unix.
    /// </summary>
    public static string Ensure(string home)
    {
        var dir = HooksDir(home);
        Directory.CreateDirectory(dir);
        foreach (var hook in ClientHooks)
        {
            var path = Path.Combine(dir, hook);
            var content = hook == "prepare-commit-msg" ? PrepareCommitMsgScript() : ForwardingScript(hook);
            WriteHookFile(path, content);
        }

        return dir;
    }

    /// <summary>
    /// Adds git-hook and co-author environment variables to <paramref name="env"/> when <paramref name="tool"/> has a
    /// verified co-author identity and <paramref name="aiflow"/> is available. Pure: does not write files.
    /// </summary>
    public static void ApplyEnv(JsonObject env, string? tool, string? model, string home,
        IReadOnlyList<string>? aiflow, Func<string, string?>? getEnv = null)
    {
        if (aiflow is not { Count: > 0 } || CoAuthor.Format(tool, model) is not { } coAuthor)
        {
            return;
        }

        var reader = getEnv ?? Environment.GetEnvironmentVariable;
        var origRaw = reader("GIT_CONFIG_COUNT");
        var origCount = int.TryParse(origRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : 0;

        env["TAKT_ORIG_GIT_CONFIG_COUNT"] = origCount.ToString(CultureInfo.InvariantCulture);
        env["GIT_CONFIG_COUNT"] = (origCount + 1).ToString(CultureInfo.InvariantCulture);
        env[$"GIT_CONFIG_KEY_{origCount}"] = "core.hooksPath";
        env[$"GIT_CONFIG_VALUE_{origCount}"] = ForwardSlashes(HooksDir(home));
        env[CoAuthor.EnvVariable] = coAuthor;
        env["TAKT_HOOK_BIN"] = ForwardSlashes(aiflow[0]);
        env["TAKT_HOOK_DLL"] = aiflow.Count > 1 && !string.IsNullOrEmpty(aiflow[1])
            ? ForwardSlashes(aiflow[1])
            : string.Empty;
    }

    private static string ForwardSlashes(string path) => path.Replace('\\', '/');

    private static string ForwardingScript(string hookName) => string.Join("\n",
        "#!/bin/sh",
        "if [ \"${TAKT_IN_GIT_HOOK:-${AIFLOW_IN_GIT_HOOK:-}}\" != \"1\" ]; then",
        "  orig_count=\"${TAKT_ORIG_GIT_CONFIG_COUNT:-${AIFLOW_ORIG_GIT_CONFIG_COUNT:-0}}\"",
        "  real_dir=$(GIT_CONFIG_COUNT=\"$orig_count\" git rev-parse --git-path hooks </dev/null 2>/dev/null)",
        "  self_dir=$(CDPATH= cd -- \"$(dirname -- \"$0\")\" && pwd)",
        "  if [ -n \"$real_dir\" ] && [ -d \"$real_dir\" ]; then",
        "    real_abs=$(CDPATH= cd -- \"$real_dir\" && pwd)",
        $"    if [ \"$real_abs\" != \"$self_dir\" ] && [ -x \"$real_abs/{hookName}\" ]; then",
        $"      TAKT_IN_GIT_HOOK=1 GIT_CONFIG_COUNT=\"$orig_count\" exec \"$real_abs/{hookName}\" \"$@\"",
        "    fi",
        "  fi",
        "fi",
        "exit 0") + "\n";

    private static string PrepareCommitMsgScript() => string.Join("\n",
        "#!/bin/sh",
        "if [ \"${TAKT_IN_GIT_HOOK:-${AIFLOW_IN_GIT_HOOK:-}}\" != \"1\" ]; then",
        "  orig_count=\"${TAKT_ORIG_GIT_CONFIG_COUNT:-${AIFLOW_ORIG_GIT_CONFIG_COUNT:-0}}\"",
        "  real_dir=$(GIT_CONFIG_COUNT=\"$orig_count\" git rev-parse --git-path hooks </dev/null 2>/dev/null)",
        "  self_dir=$(CDPATH= cd -- \"$(dirname -- \"$0\")\" && pwd)",
        "  if [ -n \"$real_dir\" ] && [ -d \"$real_dir\" ]; then",
        "    real_abs=$(CDPATH= cd -- \"$real_dir\" && pwd)",
        "    if [ \"$real_abs\" != \"$self_dir\" ] && [ -x \"$real_abs/prepare-commit-msg\" ]; then",
        "      TAKT_IN_GIT_HOOK=1 GIT_CONFIG_COUNT=\"$orig_count\" \"$real_abs/prepare-commit-msg\" \"$@\"",
        "      rc=$?",
        "      if [ \"$rc\" -ne 0 ]; then",
        "        exit \"$rc\"",
        "      fi",
        "    fi",
        "  fi",
        "fi",
        "coauthor=\"${TAKT_COAUTHOR:-${AIFLOW_COAUTHOR:-}}\"",
        "skip_coauthor=\"${TAKT_SKIP_COAUTHOR:-${AIFLOW_SKIP_COAUTHOR:-}}\"",
        "hook_bin=\"${TAKT_HOOK_BIN:-${AIFLOW_HOOK_BIN:-}}\"",
        "hook_dll=\"${TAKT_HOOK_DLL:-${AIFLOW_HOOK_DLL:-}}\"",
        "if [ -n \"$coauthor\" ] && [ \"$skip_coauthor\" != \"1\" ] && [ -n \"$hook_bin\" ]; then",
        "  if [ -n \"$hook_dll\" ]; then",
        "    \"$hook_bin\" \"$hook_dll\" git-hook prepare-commit-msg \"$@\" </dev/null >/dev/null 2>&1 || true",
        "  else",
        "    \"$hook_bin\" git-hook prepare-commit-msg \"$@\" </dev/null >/dev/null 2>&1 || true",
        "  fi",
        "fi",
        "exit 0") + "\n";

    private static void WriteHookFile(string path, string content)
    {
        if (File.Exists(path) && string.Equals(File.ReadAllText(path, Utf8NoBom), content, StringComparison.Ordinal))
        {
            EnsureExecutable(path);
            return;
        }

        var tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, content, Utf8NoBom);
            EnsureExecutable(tmp);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try
                {
                    File.Delete(tmp);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static void EnsureExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }
}
