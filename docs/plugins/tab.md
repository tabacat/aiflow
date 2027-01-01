# A tab in the panel (`tab`)

Back to [Plugins of the takt app](../plugins.md).

With the right `tab` the plugin has a tab of its own in the local panel, before "Settings", with the name from `plugin.json`
in the language of takt.
The page is yours: any HTML, scripts and styles from the folder `tab/` of the package. `tab/index.html` must be there.

```html
<!doctype html>
<meta charset="utf-8">
<link rel="stylesheet" href="takt.css">
<script src="takt.js"></script>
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

**`takt.js` is necessary.** takt serves it and `takt.css` beside your files. The script tells the panel that the page is
there; a page that has not said so in 15 seconds counts as one that does not answer. It also takes over the look of the panel:

- `lang` and `color-scheme` of the root element;
- the variables `--takt-bg`, `--takt-surface`, `--takt-surface-2`, `--takt-ink`, `--takt-muted`, `--takt-line`,
  `--takt-line-strong`, `--takt-link`, `--takt-ok`, `--takt-warn`, `--takt-fail`, `--takt-focus`, `--takt-font`
  and `--takt-mono`;
- the event `takt:look` of the window after each change of the theme or the language, with `detail: {scheme, language}`:
  `scheme` is `light` or `dark`, `language` is `ru` or `en`.

`takt.css` is optional: the body, links, buttons and fields in these colours.

**A link to a task** (since the API 1.3): `takt.openTask(project, task)` shows a task on the board of the panel, in the browser
and in the desktop window. The two texts are the ids that the other contracts give. When the task is gone, the panel says so. In a
page that is opened by itself, without the panel, the call does nothing.

```js
button.onclick = () => takt.openTask(idea.project, idea.task);
```

Limits and rules:

- Call `api/` with `fetch`, not with the submit of a form: the browser hides the origin of a form, and the request is refused.
- A body has at most 4 MB in each direction. takt sends nothing to the page by itself: a page that shows news asks again.
- The names `api/`, `takt.js` and `takt.css` in `tab/` belong to takt. Files and folders that begin with a dot are not
  served.
- The page cannot move the panel to another address; a link to another site needs `target="_blank"`.
- Only this page can call the plugin from a browser. Other programs of the user are not kept out: do not take the token for a
  password.
- The tab is only in the local panel, opened at `127.0.0.1`. The panel on the server does not have it.

`takt --check-plugin` also asks for the page, for `takt.js` and once for `api/`: 404 is a good answer there, 500 is not.
