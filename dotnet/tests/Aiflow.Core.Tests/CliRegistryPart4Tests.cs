using Aiflow.Core;
using Aiflow.Core.CliTools;

namespace Aiflow.Core.Tests;

[Collection("CliRegistry")]
public sealed class CliRegistryPart4Tests : IDisposable
{
    private readonly CliRegistry _saved = CliRegistry.Current;

    public void Dispose() => CliRegistry.Current = _saved;

    [Fact]
    public void ProviderModelRegex_MatchesProviderSlashModel()
    {
        Assert.Matches(Models.ProviderModelRegex(), "opencode-go/deepseek-v4");
        Assert.Matches(Models.ProviderModelRegex(), "openai/gpt-5.2:latest");
        Assert.DoesNotMatch(Models.ProviderModelRegex(), "sonnet");
        Assert.DoesNotMatch(Models.ProviderModelRegex(), "/leading-slash");
    }

    [Fact]
    public void SubscriptionsOf_HonorsRequiresKeyFileAndModelPrefixes()
    {
        var desc = new CliDescriptor(
            "cli-opencode",
            "1.0.0",
            "/plugins/opencode",
            "CliOpencode.dll",
            Enabled: true,
            CliId: "opencode",
            NameText: new CliText("opencode", "opencode"),
            Abbr: "oc",
            DefaultOn: true,
            InstallHintText: null,
            SessionHintText: null,
            Capabilities: new CliCapabilities(true, true, "holder", true, true, true, false, 200_000, ["read", "write"], ["low", "medium", "high"], [], "provider/model", FixedWindow: true),
            CoAuthor: null,
            Preamble: null,
            PreamblePath: null,
            Hooks: null,
            Harnesses: [],
            Limits: new CliLimitsDescriptor("opencode", new CliText("opencode", "opencode"), null, ["five_hour", "week", "month"], ["opencode-go/"], null, RequiresKeyFile: "opencode-go.key", PauseOnExhausted: false));

        CliRegistry.Current = new CliRegistry([desc]);

        Assert.Equal("opencode", Subscriptions.Of("opencode", null, goKey: true));
        Assert.Null(Subscriptions.Of("opencode", null, goKey: false));
        Assert.Equal("opencode", Subscriptions.Of("opencode", "opus", goKey: true));
        Assert.Null(Subscriptions.Of("opencode", "opus", goKey: false));
        Assert.Equal("opencode", Subscriptions.Of("opencode", "opencode-go/deepseek-v4", goKey: false));
        Assert.Null(Subscriptions.Of("opencode", "openai/gpt-5", goKey: true));
    }
}
