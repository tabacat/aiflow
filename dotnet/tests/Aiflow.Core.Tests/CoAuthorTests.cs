using Aiflow.Core.CliTools;

namespace Aiflow.Core.Tests;

public sealed class CoAuthorTests
{
    [Theory]
    [InlineData(CliCatalog.Antigravity, "gemini-4-neon", "Gemini (gemini-4-neon) <200291788+gemini-code-assist@users.noreply.github.com>")]
    [InlineData(CliCatalog.Antigravity, null, "Gemini <200291788+gemini-code-assist@users.noreply.github.com>")]
    [InlineData(CliCatalog.Codex, "gpt-5.4", "Codex (gpt-5.4) <267193182+codex@users.noreply.github.com>")]
    [InlineData(CliCatalog.Codex, "", "Codex <267193182+codex@users.noreply.github.com>")]
    [InlineData(CliCatalog.Cursor, "composer-1", "Cursor (composer-1) <cursoragent@cursor.com>")]
    [InlineData(CliCatalog.Opencode, "opencode-go/deepseek-v4.1-flash", "opencode (opencode-go/deepseek-v4.1-flash) <219766164+opencode-agent[bot]@users.noreply.github.com>")]
    [InlineData(CliCatalog.Qwen, "qwen3-coder", "Qwen Code (qwen3-coder) <214976079+qwen-coder[bot]@users.noreply.github.com>")]
    public void Format_maps_verified_non_claude_clis(string toolId, string? model, string expected)
    {
        Assert.Equal(expected, CoAuthor.Format(toolId, model));
    }

    [Theory]
    [InlineData(CliCatalog.Claude)]
    [InlineData("custom-my-cli")]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData(null)]
    public void Format_returns_null_for_claude_custom_and_unknown_clis(string? toolId)
    {
        Assert.Null(CoAuthor.Format(toolId, "some-model"));
    }

    [Fact]
    public void Format_sanitizes_angle_brackets_and_newlines_in_model()
    {
        var formatted = CoAuthor.Format(CliCatalog.Codex, " <gpt-5>\r\n ");
        Assert.Equal("Codex (gpt-5) <267193182+codex@users.noreply.github.com>", formatted);

        var strippedToEmpty = CoAuthor.Format(CliCatalog.Codex, "<>\r\n  ");
        Assert.Equal("Codex <267193182+codex@users.noreply.github.com>", strippedToEmpty);
    }

    [Fact]
    public void AppendTrailer_adds_blank_line_after_plain_message()
    {
        var coAuthor = CoAuthor.Format(CliCatalog.Antigravity, "gemini-4-neon")!;
        var updated = CoAuthor.AppendTrailer("Fix: handle empty input\n", coAuthor);

        Assert.Equal($"Fix: handle empty input\n\nCo-Authored-By: {coAuthor}\n", updated);
    }

    [Fact]
    public void AppendTrailer_appends_without_blank_line_to_existing_trailer_block()
    {
        var coAuthor = CoAuthor.Format(CliCatalog.Codex, "gpt-5.4")!;
        var message = "Add feature\n\nSigned-off-by: Alice <alice@example.com>\n";
        var updated = CoAuthor.AppendTrailer(message, coAuthor);

        Assert.Equal($"Add feature\n\nSigned-off-by: Alice <alice@example.com>\nCo-Authored-By: {coAuthor}\n", updated);
    }

    [Fact]
    public void AppendTrailer_inserts_before_trailing_comments()
    {
        var coAuthor = CoAuthor.Format(CliCatalog.Cursor, "composer-1")!;
        var message = "Fix bug\n\n# Please enter the commit message\n# Changes to be committed:\n";
        var updated = CoAuthor.AppendTrailer(message, coAuthor);

        Assert.Equal($"Fix bug\n\nCo-Authored-By: {coAuthor}\n\n# Please enter the commit message\n# Changes to be committed:\n", updated);
    }

    [Fact]
    public void AppendTrailer_inserts_before_git_scissor_line()
    {
        var coAuthor = CoAuthor.Format(CliCatalog.Opencode, "deepseek")!;
        var message = "Fix bug\n\nDetails here.\n# ------------------------ >8 ------------------------\n# Do not modify or remove the line above.\ndiff --git a/a b/a\n";
        var updated = CoAuthor.AppendTrailer(message, coAuthor);

        Assert.Equal(
            $"Fix bug\n\nDetails here.\n\nCo-Authored-By: {coAuthor}\n# ------------------------ >8 ------------------------\n# Do not modify or remove the line above.\ndiff --git a/a b/a\n",
            updated);
    }

    [Fact]
    public void AppendTrailer_preserves_crlf_line_endings()
    {
        var coAuthor = CoAuthor.Format(CliCatalog.Qwen, "qwen3")!;
        var updated = CoAuthor.AppendTrailer("Fix bug\r\n", coAuthor);

        Assert.Equal($"Fix bug\r\n\r\nCo-Authored-By: {coAuthor}\r\n", updated);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n\n")]
    [InlineData("# only comments\n# second line\n")]
    [InlineData("\n# ------------------------ >8 ------------------------\ndiff\n")]
    public void AppendTrailer_leaves_empty_and_comment_only_messages_untouched(string message)
    {
        var coAuthor = CoAuthor.Format(CliCatalog.Antigravity, "gemini-4-neon")!;
        Assert.Equal(message, CoAuthor.AppendTrailer(message, coAuthor));
    }

    [Fact]
    public void AppendTrailer_skips_when_email_already_present_case_insensitively()
    {
        var coAuthor = CoAuthor.Format(CliCatalog.Cursor, "composer-1")!;
        var message = "Fix bug\n\nco-authored-by: Cursor <CURSORAGENT@CURSOR.COM>\n";
        Assert.Equal(message, CoAuthor.AppendTrailer(message, coAuthor));
    }
}
