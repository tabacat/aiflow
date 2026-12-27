# Plugins of the aiflow app

A plugin is a .NET library (a DLL) that adds work of its own to aiflow. aiflow downloads it from a source that the user
added, starts it in a process of its own, watches it and shows it in **Settings → Plugins** of the local panel. What only
one user or one team needs lives in a repository of theirs; aiflow gives the common mechanism.

This is not the aiflow plugin of an agent CLI (`aiflow plugin install`): that one teaches Claude Code, Codex and others to
work with aiflow.

## Rights are a contract, not a sandbox

`plugin.json` lists the rights of a plugin. **They limit only the access to aiflow.** The code of a plugin is a usual
program: it runs as the user and can read files, use the network and start programs. aiflow does not stop that and does
not promise to. The check before an install says what the code reaches ("network", "files", "processes", "native"), as
information; a plugin can hide it. Install only what you trust.

What the rights do give: a plugin that did not declare a right cannot use that part of the API. This is checked three
times: in the package before the install, when the plugin is loaded, and by the service on each call. No right lets a
plugin change plugins: the sources, the rights and the installs belong to the user.

| Right | Contract | What it gives |
| --- | --- | --- |
| (none) | `Aiflow.Plugin` | start and stop, id, version, language, log, data folder |
| `secrets` | `Aiflow.Plugin.Secrets` | keys and passwords of the plugin in a file that only the user reads |
| `tab` | `Aiflow.Plugin.Tab` | a tab in the local panel with a page of the plugin |

## From an empty project to an installed plugin

You need the .NET 10 SDK and an installed aiflow.

**1. The package with the contracts.** `Aiflow.Plugin.Sdk` is a file of each
[aiflow release](https://github.com/tabacat/claude-plugins/releases), `Aiflow.Plugin.Sdk.<version>.nupkg`. It is not on
nuget.org. Put it into a folder, for example `packages/` of your repository, and make that folder a source in
`nuget.config`:

```xml
<configuration>
  <packageSources>
    <add key="aiflow" value="packages" />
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
package: aiflow has them.

**3. The manifest**, `plugin.json`:

```json
{
  "id": "acme-hello",
  "name": "Acme Hello",
  "description": "Says hello every minute",
  "version": "1.0.0",
  "api": "1.0",
  "entry": "Acme.Hello.dll",
  "rights": ["secrets"]
}
```

| Field | Rule |
| --- | --- |
| `id` | lowercase Latin letters, digits and `-`; it never changes |
| `version` | `1.2.3`, also `1.2.3-beta.1` |
| `api` | the version of the plugin API that you use, `major.minor`; now `1.1` (`tab` came with it) |
| `entry` | the DLL with your plugin, in the root of the package |
| `rights` | what you use from the table above; `[]` when nothing |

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
aiflow --check-plugin bin/Debug/net10.0
```

It checks the package, starts the plugin with an empty data folder, asks for the page of its tab if it has one, stops it and prints `plugin: ok acme-hello 1.0.0`, or
what is wrong. **This runs your code.**

**6. The install from your folder.** In Settings → Plugins add the full path of `bin/Debug/net10.0` as a source. A folder
with `plugin.json` is a source with this one plugin. Press "Install…", read the rights, agree. After the next build press
"Check for updates": aiflow compares the files, so the version may stay the same.

## A tab in the panel

With the right `tab` the plugin has a tab of its own in the local panel, before "Settings", with the name from `plugin.json`.
The page is yours: any HTML, scripts and styles from the folder `tab/` of the package. `tab/index.html` must be there.

```html
<!doctype html>
<meta charset="utf-8">
<link rel="stylesheet" href="aiflow.css">
<script src="aiflow.js"></script>
<h1>Ideas</h1>
<ul></ul>
<script>
  fetch("api/ideas").then((answer) => answer.json()).then((ideas) => {
    for (const idea of ideas) document.querySelector("ul").append(Object.assign(document.createElement("li"), { textContent: idea }));
  });
</script>
```

The plugin answers what the page asks for under `api/`:

```csharp
using Aiflow.Plugin.Tab;

context.Api<ITab>().OnRequest(async (request, cancellation) => (request.Method, request.Path) switch
{
    ("GET", "ideas") => TabResponse.Json(await LoadAsync(cancellation)),
    ("POST", "ideas") => TabResponse.Json(await AddAsync(request.Json<Idea>(), cancellation), 201),
    _ => TabResponse.NotFound(),
});
```

Register the handler in `StartAsync`. Requests can come at the same time. The files of the page need no handler; without one
every `api/` request gets 404. An exception is 500 for the page, and its text goes to the log of the plugin.

**Include the folder in the build:**

```xml
<None Update="plugin.json;tab/**" CopyToOutputDirectory="PreserveNewest" />
```

**Every address is relative** (`api/ideas`, `board.js`), never `/api/ideas`: the page is at
`http://localhost:<port>/<token>/`, and the port and the token are new at each start of the plugin. For the same reason
`localStorage` and cookies are lost with each start: keep the data in the plugin.

**`aiflow.js` is necessary.** aiflow serves it and `aiflow.css` beside your files. The script tells the panel that the page is
there; a page that has not said so in 15 seconds counts as one that does not answer. It also takes over the look of the panel:

- `lang` and `color-scheme` of the root element;
- the variables `--aiflow-bg`, `--aiflow-surface`, `--aiflow-surface-2`, `--aiflow-ink`, `--aiflow-muted`, `--aiflow-line`,
  `--aiflow-line-strong`, `--aiflow-link`, `--aiflow-ok`, `--aiflow-warn`, `--aiflow-fail`, `--aiflow-focus`, `--aiflow-font`
  and `--aiflow-mono`;
- the event `aiflow:look` of the window after each change of the theme or the language, with `detail: {scheme, language}`:
  `scheme` is `light` or `dark`, `language` is `ru` or `en`.

`aiflow.css` is optional: the body, links, buttons and fields in these colours.

Limits and rules:

- Call `api/` with `fetch`, not with the submit of a form: the browser hides the origin of a form, and the request is refused.
- A body has at most 4 MB in each direction. aiflow sends nothing to the page by itself: a page that shows news asks again.
- The names `api/`, `aiflow.js` and `aiflow.css` in `tab/` belong to aiflow. Files and folders that begin with a dot are not
  served.
- The page cannot move the panel to another address; a link to another site needs `target="_blank"`.
- Only this page can call the plugin from a browser. Other programs of the user are not kept out: do not take the token for a
  password.
- The tab is only in the local panel, opened at `127.0.0.1`. The panel on the server does not have it.

`aiflow --check-plugin` also asks for the page, for `aiflow.js` and once for `api/`: 404 is a good answer there, 500 is not.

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
        { "version": "1.0.0", "api": "1.0", "min_aiflow": "2.5.0", "file": "packages/acme-hello-1.0.0.zip", "sha256": "…" }
      ]
    }
  ]
}
```

- The package is a zip of the build output with `plugin.json` in its root (not in a folder).
- `sha256` is the hash of the zip: `sha256sum file.zip`, in PowerShell `Get-FileHash file.zip`. A package with another hash
  is not installed.
- `file`: a path from the folder of `index.json`, an https address, or in a GitHub source `release:<tag>/<file>` for a file
  of a release.
- `min_aiflow` is optional. aiflow offers the newest version that it can run and otherwise says which side to update.
- A broken entry is skipped; the reason is under the source in the settings.

| Source | Address |
| --- | --- |
| GitHub | `github:acme/plugins`, or `github:acme/plugins@branch`; read with `gh`, so a private repository works after `gh auth login` |
| Link | `https://acme.example/plugins/index.json`; only https, also after a redirect |
| Folder | a full path |

Limits: the catalog 4 MB, a package 100 MB, 300 MB unpacked. aiflow reads the sources when it starts, every 6 hours and by
the button. It never installs or updates anything by itself.

## The life of a plugin

- **Start.** 60 seconds for `StartAsync`. An exception is a failed start.
- **Watch.** aiflow asks the process every 15 seconds whether it lives; 60 seconds of silence is a failure.
- **Failure.** Restarts after 5 seconds, 30 seconds and 2 minutes, then the plugin stays stopped with the reason until the
  user presses "Start again". 30 minutes of work clear the count. A failure stops neither aiflow nor the queue.
- **Stop.** 10 seconds for `StopAsync`, then the process and what it started are killed. When aiflow itself is gone, the
  process ends within seconds.
- **Update.** An update without new rights is installed at once. With new rights it waits for the consent and the old
  version runs until then. A new version that does not start stays stopped: aiflow does not go back, because the data may
  be of the new version already.
- **Log.** `context.Log` and everything that the plugin writes to the console; 5 MB, the older half goes first. Do not
  write secrets there.
- **Language.** `context.Language` is the language of aiflow at the start of the plugin; it does not change while it runs.

Files, in `~/.aiflow/app-plugins/`: `plugins.json` (the sources, the installed plugins and their accepted rights) and for
each id `versions/`, `data/` (`context.DataFolder`), `secrets.json` and `log.txt`. "Remove" keeps the data and the secrets
unless the user ticks the box.

## Libraries and versions

- Your libraries go into the package beside the entry DLL (the build puts them there). You can use another version of a
  library than aiflow has.
- .NET and ASP.NET Core come from aiflow. Other assemblies of aiflow are not available.
- The names `Aiflow.Plugin` and `Aiflow.Plugin.*` belong to the contracts; a package with such a file is refused.
- The API version is `major.minor`. aiflow runs a plugin with the same major and a minor that is not newer than its own.
  Within a major the contracts only grow.
- Each plugin that is on takes about 60–80 MB of memory.
