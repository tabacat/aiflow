using Aiflow.Core.CliTools;

namespace Aiflow.Core.Tests;

[Collection(LanguageCollection.Name)]
public sealed class CliRegistryPart3Tests : IDisposable
{
    private readonly CliRegistry _prev = CliRegistry.Current;

    public void Dispose() => CliRegistry.Current = _prev;

    [Fact]
    public void MultiProviderLimitsRouteModelsAndAppearInAllProviders()
    {
        var desc = new CliDescriptor(
            "cli-antigravity",
            "1.0.0",
            Path.GetTempPath(),
            "CliAntigravity.dll",
            Enabled: true,
            CliId: "antigravity",
            NameText: new CliText("Antigravity CLI", "Antigravity CLI"),
            Abbr: "Ag",
            DefaultOn: false,
            InstallHintText: null,
            SessionHintText: null,
            Capabilities: new CliCapabilities(true, false, "none", true, false, false, false, 500_000, ["write"], ["low", "high"], [], null),
            CoAuthor: null,
            Preamble: null,
            PreamblePath: null,
            Hooks: null,
            Harnesses: [],
            Limits: new CliLimitsDescriptor(
                "antigravity",
                new CliText("Antigravity (Gemini)", "Antigravity (Gemini)"),
                null,
                ["five_hour", "week"],
                ExtraProviders:
                [
                    new CliExtraLimitsDescriptor(
                        "antigravity_3p",
                        new CliText("Antigravity (Claude/GPT)", "Antigravity (Claude/GPT)"),
                        ["five_hour", "week"],
                        ["claude", "gpt", "o1", "o3", "o4", "openai/"]),
                ]));

        CliRegistry.Current = new CliRegistry([desc]);

        Assert.Same(desc, CliRegistry.Current.FindLimitsProvider("antigravity"));
        Assert.Same(desc, CliRegistry.Current.FindLimitsProvider("antigravity_3p"));

        var all = Subscriptions.AllProviders();
        Assert.Contains(all, s => s.Id == "antigravity");
        Assert.Contains(all, s => s.Id == "antigravity_3p");

        Assert.Equal("antigravity", Subscriptions.Of("antigravity", null, goKey: false));
        Assert.Equal("antigravity", Subscriptions.Of("antigravity", "gemini-4-neon", goKey: false));
        Assert.Equal("antigravity_3p", Subscriptions.Of("antigravity", "claude-sonnet-4-6", goKey: false));
        Assert.Equal("antigravity_3p", Subscriptions.Of("antigravity", "gpt-5", goKey: false));
        Assert.Equal("antigravity_3p", Subscriptions.Of("antigravity", "openai/gpt-5", goKey: false));
    }
}
