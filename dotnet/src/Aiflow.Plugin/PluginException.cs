namespace Aiflow.Plugin;

/// <summary>A call of the aiflow API failed.</summary>
public class PluginException : Exception
{
    /// <summary>A failure without a text.</summary>
    public PluginException()
    {
    }

    /// <summary>A failure with the text of aiflow.</summary>
    public PluginException(string message)
        : base(message)
    {
    }

    /// <summary>A failure with its cause.</summary>
    public PluginException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The plugin has no right for the call. The rights are in <c>rights</c> of <c>plugin.json</c>, and the user accepts them.</summary>
public class PluginRightException : PluginException
{
    /// <summary>A refusal without a text.</summary>
    public PluginRightException()
    {
    }

    /// <summary>A refusal that names the right.</summary>
    public PluginRightException(string message)
        : base(message)
    {
    }

    /// <summary>A refusal with its cause.</summary>
    public PluginRightException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The plugin reached a limit: the number of its unfinished tasks or of its notifications. The text names the limit.</summary>
public class PluginLimitException : PluginException
{
    /// <summary>A refusal without a text.</summary>
    public PluginLimitException()
    {
    }

    /// <summary>A refusal that names the limit.</summary>
    public PluginLimitException(string message)
        : base(message)
    {
    }

    /// <summary>A refusal with its cause.</summary>
    public PluginLimitException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
