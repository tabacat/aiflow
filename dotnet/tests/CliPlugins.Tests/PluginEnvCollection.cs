using System.Diagnostics;

namespace CliPlugins.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PluginEnvCollection
{
    public const string Name = "PluginEnv";
}

internal static class PluginTestPaths
{
    public static void DeleteDir(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Remove(new DirectoryInfo(path));
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt < 2)
                {
                    Thread.Sleep(50 * (attempt + 1));
                }
            }
        }
    }

    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null, string? message = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(15);
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) >= limit)
            {
                throw new TimeoutException(message ?? $"Condition was not met within {limit.TotalMilliseconds:F0} ms.");
            }

            await Task.Delay(15).ConfigureAwait(false);
        }
    }

    private static void Remove(DirectoryInfo dir)
    {
        if (!dir.Exists)
        {
            return;
        }

        if (dir.LinkTarget is null && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo sub)
                {
                    Remove(sub);
                }
                else
                {
                    entry.Attributes = FileAttributes.Normal;
                    entry.Delete();
                }
            }
        }

        dir.Attributes = FileAttributes.Directory;
        dir.Delete();
    }
}
