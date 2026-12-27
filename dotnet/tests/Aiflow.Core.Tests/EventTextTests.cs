namespace Aiflow.Core.Tests;

public sealed class EventTextTests
{
    [Fact]
    public void Short_removes_markdown_markup()
    {
        Assert.Equal("Plan is ready: see the link and code now", EventText.Short("**Plan** is *ready*: see [the link](https://x.y/z) and `code` now"));
        Assert.Equal("first item", EventText.Short("- first item"));
        Assert.Equal("Title", EventText.Short("## Title"));
    }

    [Fact]
    public void Short_cuts_before_the_questions()
    {
        Assert.Equal("План готов", EventText.Short("План готов\n\n## Вопросы\n1. Что делать?"));
        Assert.Equal("Plan ready", EventText.Short("Plan ready\nWhich option do you want?\nmore"));
        Assert.Equal("Plan ready", EventText.Short("Plan ready\n\n## Open questions\n1. a"));
        Assert.Equal("Plan ready", EventText.Short("Plan ready\n\nThe planner has questions for you: 2\n1. a"));
        Assert.Equal("Plan ready", EventText.Short("Plan ready\n\n1. **Вопрос** про ветку"));
    }

    [Fact]
    public void Short_keeps_the_first_paragraph_and_folds_newlines()
    {
        Assert.Equal("one two", EventText.Short("one\ntwo\n\nthree"));
    }

    [Fact]
    public void Short_falls_back_when_the_text_starts_with_questions()
    {
        Assert.Equal("Вопросы к плану", EventText.Short("Вопросы к плану\n1. a\n2. b"));
        Assert.Equal("Which one?", EventText.Short("Which one?"));
    }

    [Fact]
    public void Short_is_at_most_120_characters_at_a_word()
    {
        var text = string.Join(' ', Enumerable.Repeat("слово", 60));
        var result = EventText.Short(text);

        Assert.True(result.Length <= 120);
        Assert.EndsWith("слово…", result);
    }
}
