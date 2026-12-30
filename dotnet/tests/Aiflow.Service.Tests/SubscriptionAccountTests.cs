using Aiflow.Service.Limits;

namespace Aiflow.Service.Tests;

public sealed class SubscriptionAccountTests
{
    [Fact]
    public void Same_identity_gives_the_same_value_and_each_other_one_its_own()
    {
        var first = SubscriptionAccount.Of("codex", "user-alice", "org-acme");
        var same = SubscriptionAccount.Of("codex", "user-alice", "org-acme");
        var other = SubscriptionAccount.Of("codex", "user-alice", "org-other");
        var otherProvider = SubscriptionAccount.Of("claude", "user-alice", "org-acme");

        Assert.NotNull(first);
        Assert.Equal(first, same);
        Assert.NotEqual(first, other);
        Assert.NotEqual(first, otherProvider);
        Assert.DoesNotContain("user-alice", first, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("org-acme", first, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null, "b")]
    [InlineData("", "b")]
    [InlineData("a", null)]
    [InlineData("a", "   ")]
    public void Missing_part_gives_none(string? a, string? b) => Assert.Null(SubscriptionAccount.Of("codex", a, b));
}
