using Aiflow.Plugin;
using Aiflow.Plugin.Secrets;
using Aiflow.Plugin.Tab;

namespace Aiflow.TestPlugin;

/// <summary>
/// Does what the file <c>mode</c> of its data folder says: nothing special without it, <c>crash</c> (an exception on a thread
/// after the start), <c>fail</c> (an exception in the start), <c>hang</c> (every thread of the pool is taken after the start),
/// <c>slow-stop</c> (the stop never ends), <c>no-handler</c> (nobody answers the page), <c>throw</c> (every request of the page
/// fails). <c>--check-plugin</c> has an empty data folder: there the file is in the package. The file <c>started</c> gets a line
/// with the process id at each start.
/// </summary>
public sealed class TestPlugin : IAppPlugin
{
    private IPluginContext? _context;
    private string _mode = string.Empty;

    public async Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        _context = context;
        var file = Path.Combine(context.DataFolder, "mode");
        file = File.Exists(file) ? file : Path.Combine(Path.GetDirectoryName(typeof(TestPlugin).Assembly.Location)!, "mode");
        _mode = File.Exists(file) ? (await File.ReadAllTextAsync(file, stopping)).Trim() : string.Empty;
        await File.AppendAllTextAsync(Path.Combine(context.DataFolder, "started"), $"{Environment.ProcessId}\n", stopping);

        var secrets = context.Api<ISecrets>();
        await secrets.SetAsync("token", "s3cret", stopping);
        var token = await secrets.GetAsync("token", stopping);
        var yaml = new YamlDotNet.Serialization.DeserializerBuilder().Build().Deserialize<Dictionary<string, string>>("greeting: hello");
        context.Log.Info($"{yaml["greeting"]} from {context.Id} {context.Version}, a secret of {token!.Length} characters");
        Console.WriteLine("a line of the console");

        if (_mode != "no-handler")
        {
            context.Api<ITab>().OnRequest(AnswerAsync);
        }

        switch (_mode)
        {
            case "fail":
                throw new InvalidOperationException("the board is closed");
            case "crash":
                new Thread(() =>
                {
                    Thread.Sleep(300);
                    throw new InvalidOperationException("the clock fell down");
                }).Start();
                break;
            case "hang":
                _ = Task.Delay(300, CancellationToken.None).ContinueWith(_ => TakeEveryThread(), TaskScheduler.Default);
                break;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_mode == "slow-stop")
        {
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
        }

        await File.WriteAllTextAsync(Path.Combine(_context!.DataFolder, "stopped"), "yes", cancellationToken);
        _context.Log.Info("goodbye");
    }

    private Task<TabResponse> AnswerAsync(TabRequest request, CancellationToken cancellation) => _mode == "throw"
        ? throw new InvalidOperationException("the board is closed")
        : Task.FromResult(request.Path == "echo" ? TabResponse.Text($"{request.Method} {request.Text()}") : TabResponse.NotFound());

    private static void TakeEveryThread()
    {
        ThreadPool.GetMinThreads(out var least, out var io);
        ThreadPool.SetMaxThreads(least, io);
        for (var i = 0; i < least * 2; i++)
        {
            ThreadPool.QueueUserWorkItem(_ => Thread.Sleep(Timeout.Infinite));
        }
    }
}
