using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;

namespace Aiflow.Testing;

/// <summary>
/// Reusable CLI plugin descriptors and fake <see cref="ICliPluginBridge"/> for unit tests.
/// </summary>
public static class TestCliPlugins
{
    public static CliDescriptor ClaudeDescriptor(bool enabled = true) => new(
        PluginId: "cli-claude",
        PluginVersion: "1.0.0",
        PluginFolder: "/fake/plugins/cli-claude",
        PluginEntry: "CliClaude.dll",
        Enabled: enabled,
        CliId: "claude",
        NameText: new CliText("Claude Code", "Claude Code"),
        Abbr: "CC",
        DefaultOn: true,
        InstallHintText: new CliText("npm install -g @anthropic-ai/claude-code", "npm install -g @anthropic-ai/claude-code"),
        SessionHintText: null,
        Capabilities: new CliCapabilities(
            Session: true,
            Reviews: true,
            ReviewMode: "holder",
            SteersMidTurn: true,
            Compact: true,
            Rewind: true,
            ResumesCrashed: true,
            DefaultWindow: 200_000,
            AgentAccess: ["read", "write"],
            Efforts: ["low", "medium", "high", "xhigh", "max"],
            FixedModels: ["opus", "sonnet", "haiku", "fable"],
            ModelFormat: "alias",
            FixedWindow: false,
            UuidThreadId: true,
            SkipAgentRules: true),
        CoAuthor: null,
        Preamble: null,
        PreamblePath: null,
        Hooks: new CliHooks(["PreToolUse", "UserPromptSubmit", "Stop"], PluginFlag: false, SearchGuard: true),
        Harnesses:
        [
            new CliHarnessDescriptor("claude-code", new CliText("Claude Code", "Claude Code"), new CliText("", ""), null, null, false, true, true, "claude plugin install aiflow@aiflow-local"),
            new CliHarnessDescriptor("claude-desktop", new CliText("Claude Desktop", "Claude Desktop"), new CliText("", ""), null, null, false, false, true, null),
        ],
        Limits: new CliLimitsDescriptor("claude", new CliText("Claude", "Claude"), new CliText("Claude", "Claude"), ["five_hour", "week"], PauseOnExhausted: true));

    public static CliDescriptor OpencodeDescriptor(bool enabled = true) => new(
        PluginId: "cli-opencode",
        PluginVersion: "1.0.0",
        PluginFolder: "/fake/plugins/cli-opencode",
        PluginEntry: "CliOpencode.dll",
        Enabled: enabled,
        CliId: "opencode",
        NameText: new CliText("opencode", "opencode"),
        Abbr: "oc",
        DefaultOn: true,
        InstallHintText: new CliText("npm i -g opencode-ai@latest", "npm i -g opencode-ai@latest"),
        SessionHintText: null,
        Capabilities: new CliCapabilities(
            Session: true,
            Reviews: true,
            ReviewMode: "holder",
            SteersMidTurn: true,
            Compact: true,
            Rewind: true,
            ResumesCrashed: false,
            DefaultWindow: 200_000,
            AgentAccess: ["read", "write"],
            Efforts: ["low", "medium", "high"],
            FixedModels: [],
            ModelFormat: "provider/model",
            FixedWindow: true,
            UuidThreadId: false,
            SkipAgentRules: false),
        CoAuthor: new CliCoAuthor("opencode", "219766164+opencode-agent[bot]@users.noreply.github.com"),
        Preamble: null,
        PreamblePath: null,
        Hooks: null,
        Harnesses:
        [
            new CliHarnessDescriptor("opencode", new CliText("opencode", "opencode"), new CliText("", ""), null, null, true, true, false, null),
        ],
        Limits: new CliLimitsDescriptor("opencode", new CliText("opencode", "opencode"), new CliText("opencode Go", "opencode Go"), ["five_hour", "week", "month"], ["opencode-go/"], RequiresKeyFile: "opencode-go.key"));

    public static CliDescriptor CodexDescriptor(bool enabled = true) => new(
        PluginId: "cli-codex",
        PluginVersion: "1.0.0",
        PluginFolder: "/fake/plugins/cli-codex",
        PluginEntry: "CliCodex.dll",
        Enabled: enabled,
        CliId: "codex",
        NameText: new CliText("Codex", "Codex"),
        Abbr: "Cx",
        DefaultOn: false,
        InstallHintText: new CliText("npm install -g @openai/codex", "npm install -g @openai/codex"),
        SessionHintText: new CliText("Сессии Codex работают в держателе", "Codex sessions run in the holder"),
        Capabilities: new CliCapabilities(
            Session: true,
            Reviews: true,
            ReviewMode: "oneshot",
            SteersMidTurn: true,
            Compact: true,
            Rewind: true,
            ResumesCrashed: false,
            DefaultWindow: 200_000,
            AgentAccess: ["write"],
            Efforts: ["minimal", "low", "medium", "high", "xhigh"],
            FixedModels: [],
            ModelFormat: null,
            FixedWindow: false,
            UuidThreadId: false,
            SkipAgentRules: false),
        CoAuthor: new CliCoAuthor("Codex", "267193182+codex@users.noreply.github.com"),
        Preamble: null,
        PreamblePath: null,
        Hooks: new CliHooks(["PreToolUse", "UserPromptSubmit", "Stop"], PluginFlag: true, SearchGuard: false),
        Harnesses:
        [
            new CliHarnessDescriptor("codex", new CliText("Codex", "Codex"), new CliText("", ""), null, null, true, true, false, null),
        ],
        Limits: new CliLimitsDescriptor("codex", new CliText("Codex", "Codex"), new CliText("Codex", "Codex"), ["five_hour", "week"]));

    public static CliDescriptor DescriptorFor(string toolId) => toolId switch
    {
        "claude" => ClaudeDescriptor(),
        "opencode" => OpencodeDescriptor(),
        "codex" => CodexDescriptor(),
        _ => new CliDescriptor(
            PluginId: $"cli-{toolId}",
            PluginVersion: "1.0.0",
            PluginFolder: $"/fake/plugins/cli-{toolId}",
            PluginEntry: null,
            Enabled: true,
            CliId: toolId,
            NameText: new CliText(toolId, toolId),
            Abbr: toolId.Length >= 2 ? toolId[..2].ToUpperInvariant() : toolId.ToUpperInvariant(),
            DefaultOn: true,
            InstallHintText: null,
            SessionHintText: null,
            Capabilities: new CliCapabilities(true, true, "holder", true, true, true, false, 200_000, ["read", "write"], [], [], null),
            CoAuthor: null,
            Preamble: null,
            PreamblePath: null,
            Hooks: null,
            Harnesses: [],
            Limits: null),
    };

    public static CliRegistry DefaultRegistry() => new([ClaudeDescriptor(), OpencodeDescriptor(), CodexDescriptor()]);

    /// <summary>Simple configurable <see cref="ICliPluginBridge"/> for unit tests.</summary>
    public sealed class FakeBridge(Func<string, string, JsonObject?, JsonObject?>? handler = null) : ICliPluginBridge
    {
        private readonly Func<string, string, JsonObject?, JsonObject?> _handler = handler ?? DefaultHandler(() => true, null);

        public List<(string PluginId, string Method, JsonObject? Payload)> Calls { get; } = [];

        public Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? payload = null, CancellationToken ct = default)
        {
            Calls.Add((pluginId, method, payload?.DeepClone() as JsonObject));
            return Task.FromResult(_handler(pluginId, method, payload));
        }

        public static FakeBridge SessionBridge(Func<bool> installed, string? version = null, string? claudeDir = null) =>
            new(DefaultHandler(installed, version, claudeDir));

        private static bool IsTrusted(string claudeDir, string? cwd)
        {
            if (string.IsNullOrWhiteSpace(cwd))
            {
                return true;
            }

            var file = Path.Combine(claudeDir, ".claude.json");
            if (!File.Exists(file))
            {
                return false;
            }

            var root = AiflowJson.Read(file) as JsonObject;
            var projects = root?["projects"] as JsonObject;
            if (projects is null)
            {
                return false;
            }

            var dir = Path.GetFullPath(cwd);
            while (!string.IsNullOrEmpty(dir))
            {
                foreach (var kv in projects)
                {
                    if (string.Equals(Path.GetFullPath(kv.Key), dir, StringComparison.OrdinalIgnoreCase) &&
                        kv.Value is JsonObject entry &&
                        JsonRead.Truthy(entry["hasTrustDialogAccepted"]))
                    {
                        return true;
                    }
                }

                var parent = Path.GetDirectoryName(dir);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                dir = parent;
            }

            return false;
        }

        private static Func<string, string, JsonObject?, JsonObject?> DefaultHandler(Func<bool> installed, string? version, string? claudeDir = null) => (pluginId, method, payload) =>
        {
            if (!installed())
            {
                return method switch
                {
                    "cli.check_launch" => new JsonObject { ["ok"] = false, ["error"] = $"{pluginId} is not installed" },
                    "cli.detect" => new JsonObject { ["installed"] = false },
                    _ => new JsonObject { ["error"] = $"{pluginId} is not installed" },
                };
            }

            if (method == "cli.check_launch" && pluginId == "cli-claude" && claudeDir is not null)
            {
                var cwd = JsonRead.AsString(payload?["work_folder"]) ?? JsonRead.AsString(payload?["cwd"]);
                var activeClaudeDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? claudeDir;
                if (!IsTrusted(activeClaudeDir, cwd))
                {
                    return new JsonObject
                    {
                        ["ok"] = false,
                        ["trusted"] = false,
                        ["code"] = "untrusted",
                        ["error"] = $"workspace not trusted: {cwd}",
                    };
                }
            }

            return method switch
            {
                "cli.check_launch" => new JsonObject { ["ok"] = true, ["trusted"] = true },
                "cli.detect" => new JsonObject { ["installed"] = true, ["signed_in"] = true, ["version"] = version ?? "1.0.0", ["executable"] = $"/fake/bin/{pluginId}" },
                "cli.prepare_session" or "cli.prepare_review" => new JsonObject
                {
                    ["harness"] = "adapter",
                    ["adapter_argv"] = new JsonArray("/fake/bin/adapter"),
                    ["version"] = version ?? "1.0.0",
                    ["env"] = new JsonObject(),
                },
                "cli.cleanup_session" => new JsonObject { ["ok"] = true },
                "cli.models" => new JsonObject { ["models"] = new JsonArray() },
                _ => new JsonObject { ["ok"] = true },
            };
        };
    }
}
