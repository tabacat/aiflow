using System.Text;
using Aiflow.Core;

namespace Aiflow.Service.Plugins;

/// <summary>
/// The log of one plugin: the output of its process and what the service did with it, with the time of each line. Past
/// <paramref name="max"/> bytes the older half goes. A log that cannot be written stops nothing.
/// </summary>
public sealed class PluginLog(string path, long max = PluginLog.MaxBytes)
{
    public const long MaxBytes = 5 * 1024 * 1024;

    /// <summary>A longer line of the plugin is cut into several.</summary>
    private const int MaxLine = 8000;

    private readonly Lock _gate = new();

    public void Write(string line)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, $"{Time.Iso(TimeProvider.System)} {line}\n");
                if (new FileInfo(path).Length > max)
                {
                    Cut();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Writes an output of the process until its end.</summary>
    public async Task FollowAsync(TextReader output)
    {
        var line = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            while (await output.ReadAsync(buffer).ConfigureAwait(false) is var n and > 0)
            {
                foreach (var c in buffer.AsSpan(0, n))
                {
                    if (c != '\n')
                    {
                        line.Append(c);
                    }

                    if (c == '\n' || line.Length >= MaxLine)
                    {
                        Flush();
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // the process is gone
        }

        if (line.Length > 0)
        {
            Flush();
        }

        void Flush()
        {
            Write(line.ToString().TrimEnd('\r'));
            line.Clear();
        }
    }

    /// <summary>The last <paramref name="bytes"/> of the log, from the start of a line; empty without a log.</summary>
    public static string Tail(string path, int bytes)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var cut = stream.Length > bytes;
        stream.Position = cut ? stream.Length - bytes : 0;
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        var text = reader.ReadToEnd();
        return cut ? text[(text.IndexOf('\n', StringComparison.Ordinal) + 1)..] : text;
    }

    private void Cut()
    {
        var rest = Tail(path, (int)(max / 2));
        var next = path + ".new";
        File.WriteAllText(next, rest);
        File.Move(next, path, overwrite: true);
    }
}
