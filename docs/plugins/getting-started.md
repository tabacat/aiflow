# Getting started, catalogs & lifecycle

Back to [Plugins of the takt app](../plugins.md).

## From an empty project to an installed plugin

You need the .NET 10 SDK and an installed takt.

**1. The package with the contracts.** `Aiflow.Plugin.Sdk` is a file of each
[takt release](https://github.com/tabacat/claude-plugins/releases), `Aiflow.Plugin.Sdk.<version>.nupkg`. It is not on
nuget.org. Put it into a folder, for example `packages/` of your repository, and make that folder a source in
`nuget.config`:

```xml
<configuration>
  <packageSources>
    <add key="takt" value="packages" />
  </packageSources>
</configuration>
```

**2. The project**, `Acme.Hello.csproj`; put the version of your file:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Aiflow.Plugin.Sdk" Version="2.5.0" />
    <None Update="plugin.json" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
```

The package gives the contracts only to the compiler. They are not in the output of your build and must not be in your
package: takt has them.

**3. The manifest**, `plugin.json`:

```json
{
  "id": "acme-hello",
  "name": "Acme Hello",
  "description": "Says hello every minute",
  "version": "1.0.0",
  "api": "1.1",
  "entry": "Acme.Hello.dll",
  "rights": ["secrets"]
}
```

| Field | Rule |
| --- | --- |
| `id` | lowercase Latin letters, digits and `-`; it never changes |
| `name` | what the user sees: a text, or a text for each language of takt (see below); without it the `id` |
| `description` | one or two sentences for the check before an install and the settings; the same forms; optional |
| `version` | `1.2.3`, also `1.2.3-beta.1` |
| `api` | the version of the plugin API that you use, `major.minor`; now `1.8` |
| `entry` | the DLL with your plugin, in the root of the package |
| `rights` | what you use from the [rights table](../plugins.md#rights-are-a-contract-not-a-sandbox); `[]` when nothing |
| `tools` | only with the right `agents.tools`: see [Tools & agents](agents-and-tools.md#tools-for-agents) |
| `agents`, `checks` | only with the right `agents`: see [Tools & agents](agents-and-tools.md#agents) |

**Two languages.** `name` and `description` are a string, shown in every language, or an object with the languages of
takt, now `en` and `ru`:

```json
"name": { "en": "Ideas", "ru": "Идеи" }
```

The user sees the text in the language of takt, else the English one, else the one that there is, also after a change of
the language, without a new install. Each field chooses by itself. Each text becomes one line of at most 300 characters. An
empty text, a value that is not a string and another key count as absent. The `description` of a tool is not such a field:
a model reads it.

A takt that does not know the object shows the `id` and runs the plugin as usual.

**4. The code.** The entry DLL has exactly one public class with `IAppPlugin` and a constructor without parameters:

```csharp
using Aiflow.Plugin;
using Aiflow.Plugin.Secrets;

public sealed class Hello : IAppPlugin
{
    private Task _work = Task.CompletedTask;

    public async Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        var secrets = context.Api<ISecrets>();
        if (await secrets.GetAsync("token", stopping) is null)
        {
            context.Log.Info("there is no token yet");
        }

        _work = RunAsync(context, stopping); // the start returns, the work goes on
    }

    public async Task StopAsync(CancellationToken cancellationToken) => await _work;

    private static async Task RunAsync(IPluginContext context, CancellationToken stopping)
    {
        try
        {
            while (true)
            {
                context.Log.Info("hello");
                await Task.Delay(TimeSpan.FromMinutes(1), stopping);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
```

**5. The check**, without an install:

```
dotnet build
takt --check-plugin bin/Debug/net10.0
```

It checks the package, starts the plugin with an empty data folder, asks for the page of its tab if it has one, stops it and prints `plugin: ok acme-hello 1.0.0`, or
what is wrong. **This runs your code.**

**6. The install from your folder.** In Settings → Plugins add the full path of `bin/Debug/net10.0` as a source. A folder
with `plugin.json` is a source with this one plugin. Press "Install…", read the rights, agree. After the next build press
"Check for updates": takt compares the files, so the version may stay the same.

## A catalog for others

A source is a folder, an https address or a GitHub repository with `index.json`:

```json
{
  "schema": 1,
  "plugins": [
    {
      "id": "acme-hello",
      "name": "Acme Hello",
      "description": "Says hello every minute",
      "versions": [
        { "version": "1.0.0", "api": "1.0", "min_takt": "2.5.0", "file": "packages/acme-hello-1.0.0.zip", "sha256": "…" }
      ]
    }
  ]
}
```

- `name` and `description` have the same forms as in `plugin.json`: copy them as they are.
- The package is a zip of the build output with `plugin.json` in its root (not in a folder).
- `sha256` is the hash of the zip: `sha256sum file.zip`, in PowerShell `Get-FileHash file.zip`. A package with another hash
  is not installed.
- `file`: a path from the folder of `index.json`, an https address, or in a GitHub source `release:<tag>/<file>` for a file
  of a release.
- `min_takt` is optional. takt offers the newest version that it can run and otherwise says which side to update.
- A broken entry is skipped; the reason is under the source in the settings.

| Source | Address |
| --- | --- |
| GitHub | `github:acme/plugins`, or `github:acme/plugins@branch`; read with `gh`, so a private repository works after `gh auth login` |
| Link | `https://acme.example/plugins/index.json`; only https, also after a redirect |
| Folder | a full path |

Limits: the catalog 4 MB, a package 100 MB, 300 MB unpacked. takt reads the sources when it starts, every 6 hours and by
the button. It never installs or updates anything by itself.

## The life of a plugin

- **Start.** 60 seconds for `StartAsync`. An exception is a failed start.
- **Watch.** takt asks the process every 15 seconds whether it lives; 60 seconds of silence is a failure.
- **Failure.** Restarts after 5 seconds, 30 seconds and 2 minutes, then the plugin stays stopped with the reason until the
  user presses "Start again". 30 minutes of work clear the count. A failure stops neither takt nor the queue.
- **Stop.** 10 seconds for `StopAsync`, then the process and what it started are killed. When takt itself is gone, the
  process ends within seconds.
- **Update.** An update that needs nothing new is installed at once. With a new right, or an agent that may write or use a tool of
  another plugin for the first time, it waits for the consent and the old version runs until then. A new version that does not start stays stopped: takt does not go back, because the data may
  be of the new version already.
- **Log.** `context.Log` and everything that the plugin writes to the console; 5 MB, the older half goes first. Do not
  write secrets there.
- **Language.** `context.Language` is the language of takt at the start of the plugin; it does not change while it runs.

Files, in `~/.takt/app-plugins/`: `plugins.json` (the sources, the installed plugins, their accepted rights and agents,
what the user chose for the agents) and for
each id `versions/`, `data/` (`context.DataFolder`), `secrets.json` and `log.txt`; `events.db` has the events of the
queue while a plugin with that right is installed. "Remove" keeps the data and the secrets
unless the user ticks the box.

## Libraries and versions

- Your libraries go into the package beside the entry DLL (the build puts them there). You can use another version of a
  library than takt has.
- .NET and ASP.NET Core come from takt. Other assemblies of takt are not available.
- The names `Aiflow.Plugin` and `Aiflow.Plugin.*` belong to the contracts; a package with such a file is refused.
- The API version is `major.minor`. takt runs a plugin with the same major and a minor that is not newer than its own.
  Within a major the contracts only grow. A plugin for 1.0 runs in every takt with an API 1.x.
- Each plugin that is on takes about 60–80 MB of memory.
