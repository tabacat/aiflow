using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.PluginHost;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>
/// The calls of one plugin to aiflow. A method is <c>&lt;right&gt;.&lt;name&gt;</c>, and each call is checked against the rights
/// that the user agreed to: what the process of the plugin thinks of its rights does not count.
/// </summary>
/// <param name="rights">The accepted rights.</param>
/// <param name="secretsFile">The file of the plugin's secrets.</param>
/// <param name="queue">The calls about projects, tasks, events and notifications; null: only the secrets.</param>
public sealed class PluginApiCalls(IReadOnlyList<string> rights, string secretsFile, PluginConnection.Handler? queue = null)
{
    private const int MaxName = 200;
    private const int MaxValue = 64_000;

    private readonly Lock _gate = new();

    /// <summary>The answer of a call.</summary>
    /// <exception cref="PluginCallException">There is no right for it, or it failed.</exception>
    public async Task<JsonNode?> AnswerAsync(string method, JsonObject args, CancellationToken cancellation)
    {
        var right = method.LastIndexOf('.') is var dot and > 0 ? method[..dot] : string.Empty;
        if (!rights.Contains(right))
        {
            throw new PluginCallException(PluginCallException.Right, PluginRights.Refusal(right.Length > 0 ? right : method));
        }

        return method switch
        {
            "secrets.get" => Secrets()[Name(args)]?.DeepClone(),
            "secrets.names" => PluginStore.Texts(Secrets().Select(s => s.Key)),
            "secrets.set" => Set(Name(args), Value(args)),
            "secrets.remove" => Set(Name(args), null),
            _ when queue is not null && right != PluginRights.Secrets => await queue(method, args, cancellation).ConfigureAwait(false),
            _ => throw NoCall(method),
        };
    }

    /// <summary>The refusal of a method that this aiflow does not have.</summary>
    internal static PluginCallException NoCall(string method) =>
        new(PluginCallException.Failed, L($"в aiflow нет вызова {method}", $"aiflow has no call {method}"));

    private static string Name(JsonObject args) =>
        JsonRead.AsString(args["name"]) is { Length: > 0 and <= MaxName } name ? name
            : throw new PluginCallException(PluginCallException.Failed,
                L($"имя ключа — от 1 до {MaxName} знаков", $"the name of a secret has 1 to {MaxName} characters"));

    private static string Value(JsonObject args) =>
        JsonRead.AsString(args["value"]) is { Length: <= MaxValue } value ? value
            : throw new PluginCallException(PluginCallException.Failed,
                L($"значение ключа — текст до {MaxValue} знаков", $"the value of a secret is a text up to {MaxValue} characters"));

    private JsonObject Secrets()
    {
        lock (_gate)
        {
            if (!File.Exists(secretsFile))
            {
                return [];
            }

            return AiflowJson.Read(secretsFile) as JsonObject
                ?? throw new PluginCallException(PluginCallException.Failed, L("файл ключей плагина повреждён", "the file of the secrets is damaged"));
        }
    }

    private JsonNode? Set(string name, string? value)
    {
        lock (_gate)
        {
            var secrets = Secrets();
            if (value is null)
            {
                secrets.Remove(name);
            }
            else
            {
                secrets[name] = value;
            }

            // the new file is whole and closed to others before it takes the place of the old one
            Directory.CreateDirectory(Path.GetDirectoryName(secretsFile)!);
            var next = secretsFile + ".new";
            OwnerFiles.Write(next, AiflowJson.TextModeBytes(AiflowJson.Text(secrets)));
            File.Move(next, secretsFile, overwrite: true);
            return null;
        }
    }
}
