using System.Diagnostics;
using Aiflow.Testing;

namespace Aiflow.PluginHost.Tests;

/// <summary>An empty project of an author with the package of the contracts from a local folder (docs/plugins.md).</summary>
public sealed class SdkTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aiflow-sdk-").FullName;

    public void Dispose() => TempDirs.Delete(_dir);

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_dir, name), text);

    [Fact]
    public void A_plugin_builds_with_the_package_and_has_no_contract_in_its_output()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var feed = Path.Combine(RepoPaths.Root, "dotnet", "src", "Aiflow.Plugin.Sdk", "bin", configuration);
        var package = new FileInfo(Assert.Single(Directory.GetFiles(feed, "Aiflow.Plugin.Sdk.*.nupkg")));
        var version = package.Name["Aiflow.Plugin.Sdk.".Length..^".nupkg".Length];
        Write("nuget.config", $"""
            <configuration>
              <config><add key="globalPackagesFolder" value="packages" /></config>
              <packageSources><clear /><add key="aiflow" value="{feed}" /></packageSources>
            </configuration>
            """);
        Write("Acme.Hello.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Aiflow.Plugin.Sdk" Version="{version}" />
                <None Update="plugin.json;tab/**" CopyToOutputDirectory="PreserveNewest" />
              </ItemGroup>
            </Project>
            """);
        Write("plugin.json", """{"id":"acme-hello","version":"1.0.0","api":"1.1","entry":"Acme.Hello.dll","rights":["secrets","tab"]}""");
        Directory.CreateDirectory(Path.Combine(_dir, "tab"));
        Write("tab/index.html", "<!doctype html><script src=\"aiflow.js\"></script>");
        Write("Hello.cs", """
            using Aiflow.Plugin;
            using Aiflow.Plugin.Secrets;
            using Aiflow.Plugin.Tab;

            public sealed class Hello : IAppPlugin
            {
                public async Task StartAsync(IPluginContext context, CancellationToken stopping)
                {
                    var names = await context.Api<ISecrets>().NamesAsync(stopping);
                    context.Api<ITab>().OnRequest(async (request, cancellation) =>
                    {
                        await Task.Yield();
                        return request.Path == "names" ? TabResponse.Json(names) : TabResponse.NotFound();
                    });
                }

                public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            }
            """);

        Build();

        var output = Path.Combine(_dir, "bin", "Debug", "net10.0");
        Assert.Equal(["Acme.Hello.dll"], Directory.GetFiles(output, "*.dll").Select(Path.GetFileName));
        var stderr = new StringWriter();
        Assert.True(PluginCheck.Run(output, TextWriter.Null, stderr) == 0, stderr.ToString());
    }

    private void Build()
    {
        var info = new ProcessStartInfo("dotnet", ["build", "--nologo", "-nodeReuse:false", "-warnaserror"])
        {
            WorkingDirectory = _dir,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            info.Environment.Remove(name); // of the build that runs these tests
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        Assert.True(process.WaitForExit(TimeSpan.FromMinutes(5)), "the build does not end");
        Assert.True(process.ExitCode == 0, output.Result);
    }
}
