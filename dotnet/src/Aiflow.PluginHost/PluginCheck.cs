using Aiflow.Core;

namespace Aiflow.PluginHost;

/// <summary>
/// <c>aiflow --check-plugin &lt;folder&gt;</c>: loads the plugin of an unpacked package in this process with the rights of its
/// <c>plugin.json</c>, starts and stops it, then makes the check of the install. For authors and for CI, which runs it in the
/// published single file. The aiflow home is not touched: the API has no projects, tasks and events, and what the plugin
/// queues or shows goes to the output.
/// </summary>
public static class PluginCheck
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    public static int Run(string folder, TextWriter stdout, TextWriter stderr)
    {
        var data = Path.Combine(Path.GetTempPath(), $"aiflow-check-plugin-{Environment.ProcessId}");
        try
        {
            var manifest = PluginManifest.Read(folder);
            if (manifest.Api.Problem(PluginApi.Current) is { } old)
            {
                throw new AiflowError(old);
            }

            if (PluginRights.App.TooNew(manifest.Api, manifest.Rights).FirstOrDefault() is { } tooNew)
            {
                throw new AiflowError(tooNew);
            }

            Directory.CreateDirectory(data);
            var plugin = PluginLoader.Load(folder, manifest.Entry, manifest.Rights, PluginRights.App);
            var context = new PluginContext(manifest.Id, manifest.Version, Lang.Current, data, new ConsoleLog(stdout),
                manifest.Rights, right => PluginApis.StandIn(right, stdout));
            using var stopping = new CancellationTokenSource();
            Task.Run(() => plugin.StartAsync(context, stopping.Token)).WaitAsync(Limit).GetAwaiter().GetResult();
            stopping.Cancel();
            Task.Run(() => plugin.StopAsync(CancellationToken.None)).WaitAsync(Limit).GetAwaiter().GetResult();

            var findings = PackageInspector.Inspect(folder, manifest, PluginRights.App);
            foreach (var problem in findings.Problems)
            {
                stderr.Write($"plugin: {problem}\n");
            }

            if (findings.Problems.Count > 0)
            {
                return 1;
            }

            stdout.Write($"plugin: ok {manifest.Id} {manifest.Version}\n");
            return 0;
        }
#pragma warning disable CA1031 // whatever the plugin throws is what the check is for
        catch (Exception e)
#pragma warning restore CA1031
        {
            stderr.Write($"plugin: {(e is AiflowError ? e.Message : PluginLoadException.TextOf(e))}\n");
            return 1;
        }
        finally
        {
            TryDelete(data);
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
