using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Service.Limits;

namespace Aiflow.Service.Tests;

/// <summary>The fingerprint of a subscription: the same login gives the same one, half an identity gives none.</summary>
public sealed class SubscriptionAccountTests : ServiceCase
{
    private const string User = "0a6f1f2c-user";
    private const string Organization = "7be2d9a4-org";

    private void Login(string? user = User, string? organization = Organization) =>
        AiflowJson.Write(ClaudeAccount, new JsonObject
        {
            ["oauthAccount"] = new JsonObject
            {
                ["accountUuid"] = user,
                ["organizationUuid"] = organization,
                ["emailAddress"] = "user@example.com",
            },
        });

    private LimitsMonitor Monitor() => new(Seams, Home, () => [], _ => { }, () => null, work => { }, LogText.WriteLine);

    private static string? Account(JsonNode? limits, string provider) => JsonRead.AsString(
        ((JsonArray)limits!["providers"]!).Single(p => JsonRead.AsString(p!["id"]) == provider)!["account"]);

    [Fact]
    public void Same_identity_gives_the_same_value_and_each_other_one_its_own()
    {
        var first = SubscriptionAccount.Of("codex", "a", "b");

        Assert.Matches("^[0-9a-f]{32}$", first);
        Assert.Equal(first, SubscriptionAccount.Of("codex", "a", "b"));
        Assert.Equal(4, new[] { first, SubscriptionAccount.Of("codex", "a", "c"), SubscriptionAccount.Of("codex", "c", "b"),
            SubscriptionAccount.Of("claude", "a", "b") }.Distinct().Count());
    }

    [Theory]
    [InlineData(null, "b")]
    [InlineData("a", null)]
    [InlineData("a", " ")]
    public void Missing_part_gives_none(string? a, string? b) => Assert.Null(SubscriptionAccount.Of("codex", a, b));

    [Fact]
    public void Claude_account_follows_the_login_file()
    {
        var monitor = Monitor();
        Assert.Null(Account(monitor.Limits(), "claude"));

        Login();
        var first = Account(monitor.Limits(), "claude");
        Assert.Equal(SubscriptionAccount.Of("claude", User, Organization), first);

        Login(user: "another");
        File.SetLastWriteTimeUtc(ClaudeAccount, DateTime.UtcNow.AddMinutes(1));
        Assert.NotEqual(first, Account(monitor.Limits(), "claude"));

        Login(organization: null);
        File.SetLastWriteTimeUtc(ClaudeAccount, DateTime.UtcNow.AddMinutes(2));
        Assert.Null(Account(monitor.Limits(), "claude"));

        File.WriteAllText(ClaudeAccount, "{ half");
        Assert.Null(Account(monitor.Limits(), "claude"));
    }

    [Fact]
    public void Claude_config_dir_has_its_own_account_and_no_fallback()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Equal(Path.Combine(profile, ".claude.json"), SubscriptionAccount.ClaudeFile(_ => null));
        Assert.Equal(Path.Combine("d", ".claude.json"), SubscriptionAccount.ClaudeFile(name => name == "CLAUDE_CONFIG_DIR" ? "d" : null));
    }

    [Fact]
    public void Identities_and_the_key_are_in_no_state_and_no_log()
    {
        Login();
        GlobalSettings.WriteKey("sk-secret-7");
        var monitor = Monitor();
        monitor.Tick();
        var limits = monitor.Limits();
        var text = AiflowJson.Line(limits) + LogText;

        Assert.Equal(SubscriptionAccount.Of("opencode", "sk-secret-7"), Account(limits, "opencode"));
        foreach (var raw in new[] { User, Organization, "user@example.com", "sk-secret-7" })
        {
            Assert.DoesNotContain(raw, text, StringComparison.Ordinal);
        }
    }
}
