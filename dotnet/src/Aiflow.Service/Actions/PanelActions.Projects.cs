using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Tools.Sessions;
using static Aiflow.Core.Lang;
using static Aiflow.Service.Actions.ActionReplies;

namespace Aiflow.Service.Actions;

/// <summary>The projects of the panel: their groups, their folders, a new project and one that goes.</summary>
public sealed partial class PanelActions
{
    /// <summary>
    /// <c>project_groups</c> <c>{op, ...}</c>: the groups of projects of the machine (<see cref="ProjectGroups"/>);
    /// → <c>{ok, project_groups}</c> with the groups of the projects this panel serves. A bad request is 400, nothing written.
    /// A user of the server reaches only what the snapshot shows him: the open projects and the groups with two of them.
    /// A group that he does not see stays as it is: he cannot name it, take an open project out of it or put one into it.
    /// </summary>
    private (int, JsonObject) ProjectGroupsAction(JsonObject body)
    {
        bool Known(string key) => _c.Projects.TryGetStore(key, out var store) && (!_remote || RemoteState.Open(store));
        var result = GlobalSettings.ChangeGroups(groups =>
            (_remote ? HiddenGroupError(groups, body, Known) : null) is { } error
                ? new ProjectGroups.Result(null, error)
                : ProjectGroups.Apply(groups, body, Known));
        if (result.Groups is not { } list)
        {
            return Error(400, result.Error ?? string.Empty);
        }

        _c.Host?.Feed.Changed();
        _c.Host?.NodeStateChanged();
        return Ok(new JsonObject { ["project_groups"] = ProjectGroups.ToJson(ProjectGroups.Visible(list, Known)) });
    }

    // The refusal of an operation that would change a group the snapshot does not show, or null. A closed project gets
    // the answer of an unknown one from ProjectGroups.Apply.
    private static string? HiddenGroupError(IReadOnlyList<ProjectGroup> groups, JsonObject body, Func<string, bool> known)
    {
        var visible = ProjectGroups.Visible(groups, known).Select(g => g.Id).ToHashSet();
        var hidden = groups.Where(g => !visible.Contains(g.Id)).ToList();
        string?[] named = [JsonRead.AsString(body["id"]), JsonRead.AsString(body["key"]), JsonRead.AsString(body["target"])];
        if (hidden.Any(g => named.Contains(g.Id)))
        {
            return L("нет такой группы", "no such group");
        }

        return hidden.SelectMany(g => g.Keys).Where(known).Any(named.Contains)
            ? L("группу этого проекта можно менять только на его компьютере", "the group of this project can be changed only on its computer")
            : null;
    }

    // only the root of the project from the registry: no path is taken from the request
    private (int, JsonObject) OpenFolder(Store store) =>
        _c.Opener.OpenFolder(store.Root) ? Ok() : Error(400, L("папку проекта не открыть", "cannot open the project folder"));

    /// <summary>
    /// <c>open_attached_folder</c> <c>{value: path}</c>: opens a folder attached to the project. Only a path from the
    /// project's <c>folders</c> is opened, and only when it is on disk.
    /// </summary>
    private (int, JsonObject) OpenAttachedFolder(Store store, JsonObject body)
    {
        if (AttachedFolders.Find(store.Config(), Value(body)) is not { } folder)
        {
            return Error(400, L("папка не подключена к проекту", "the folder is not attached to the project"));
        }

        if (!Directory.Exists(folder.Path))
        {
            return Error(400, L("папки нет на диске", "the folder is not on disk"));
        }

        return _c.Opener.OpenFolder(folder.Path) ? Ok() : Error(400, L("папку не открыть", "cannot open the folder"));
    }

    private static readonly HashSet<string> BlockedWindowsExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".com", ".msi", ".scr", ".pif", ".lnk", ".vbs", ".vbe", ".wsf", ".wsh", ".ps1", ".reg",
    };

    /// <summary>Strips a spurious leading slash before a Windows drive letter (<c>/C:/foo</c> → <c>C:/foo</c>).</summary>
    internal static string NormalizeWindowsDrivePath(string path) =>
        path.Length >= 4 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':' && (path[3] == '/' || path[3] == '\\')
            ? path[1..]
            : path;

    /// <summary>
    /// <c>open_file</c> <c>{value: path, project?, sid?}</c>: opens an existing non-executable file in the OS default
    /// application. Relative paths resolve against the hosted session's <c>cwd</c> first, then the project root.
    /// </summary>
    private (int, JsonObject) OpenFile(JsonObject body)
    {
        var raw = Value(body).Trim();
        if (raw.Length == 0)
        {
            return Error(400, L("путь к файлу не указан", "file path is empty"));
        }

        var normalized = NormalizeWindowsDrivePath(raw);
        string fullPath;
        try
        {
            if (Path.IsPathFullyQualified(normalized))
            {
                fullPath = Path.GetFullPath(normalized);
            }
            else
            {
                var baseDir = ResolveFileBaseDir(body);
                if (baseDir is null)
                {
                    return Error(400, L("не удалось определить папку для относительного пути", "cannot resolve a relative file path"));
                }

                fullPath = Path.GetFullPath(Path.Combine(baseDir, normalized));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Error(400, L("некорректный путь к файлу", "invalid file path"));
        }

        if (Directory.Exists(fullPath))
        {
            return Error(400, L("это папка, а не файл", "the path is a folder, not a file"));
        }

        if (!File.Exists(fullPath))
        {
            return Error(400, L("файла нет на диске", "the file is not on disk"));
        }

        if (_c.Seams.Platform == "windows" && BlockedWindowsExtensions.Contains(Path.GetExtension(fullPath)))
        {
            return Error(400, L("нельзя открывать исполняемый файл или скрипт", "cannot open an executable or script file"));
        }

        return _c.Opener.OpenFile(fullPath) ? Ok() : Error(400, L("файл не открыть", "cannot open the file"));
    }

    private string? ResolveFileBaseDir(JsonObject body)
    {
        var sid = JsonRead.AsString(body["sid"])?.Trim();
        if (!string.IsNullOrEmpty(sid)
            && HostedSessions.Read(sid, _c.HostedSeams?.Home) is { } record
            && JsonRead.AsString(record["cwd"]) is { Length: > 0 } cwd
            && Directory.Exists(cwd))
        {
            return cwd;
        }

        var project = JsonRead.AsString(body["project"])?.Trim();
        if (!string.IsNullOrEmpty(project)
            && _c.Projects.TryGetStore(project, out var store)
            && Directory.Exists(store.Root))
        {
            return store.Root;
        }

        return null;
    }

    private (int, JsonObject) Forget(Store store)
    {
        if (!_c.Service)
        {
            return Error(400, L("проекты убираются только из общей панели службы", "projects are removed only from the service panel"));
        }

        _c.Forget(store.Root);
        return Ok();
    }

    // a root that the panel already serves
    private bool Registered(string root) => _c.Projects.TryGetStore(PanelLinks.ProjectKey(root), out _);

    /// <summary><c>probe_project</c>: what the "Add project" dialog knows about a folder (see <see cref="ProjectSetup.Probe"/>).</summary>
    // git of the probe is the real one: it only reads the repository, and the seam of the programs stands for the model lists in tests.
    private (int, JsonObject) ProbeProject(JsonObject body) => (200, ProjectSetup.Probe(Value(body), ProcessRunner.Default, Registered));

    /// <summary>
    /// <c>add_project</c>: the folder of a git repository joins the service. A repository without aiflow gets the steps of
    /// <c>aiflow init</c> with the chosen base branch and limits; one with aiflow gets only what differs. The registry
    /// takes the project only after the setup went through.
    /// </summary>
    private (int, JsonObject) AddProject(JsonObject body)
    {
        if (_c.Register is not { } register)
        {
            return Error(400, L("проекты добавляются только в общей панели службы", "projects are added only in the service panel"));
        }

        var form = AiflowJson.Parse(Value(body)) as JsonObject
            ?? throw new ArgumentException(L("нет данных проекта", "no project data"));
        var probe = ProjectSetup.Probe(JsonRead.Str(JsonRead.Or(form["path"], string.Empty)), ProcessRunner.Default, Registered);
        if (probe["exists"]?.GetValue<bool>() != true)
        {
            return Error(400, L("папка не найдена", "the folder is not found"));
        }

        if (probe["git"]?.GetValue<bool>() != true)
        {
            return Error(400, L("в папке нет git-репозитория — выберите корень репозитория или выполните git init",
                "the folder has no git repository: choose the root of the repository or run git init"));
        }

        if (probe["registered"]?.GetValue<bool>() == true)
        {
            return Error(400, L("проект уже есть в службе", "the project is already in the service"));
        }

        var root = JsonRead.Str(probe["path"]);
        var baseBranch = OneLine(JsonRead.Str(JsonRead.Or(form["base"], string.Empty)), 200);
        if (baseBranch.Length == 0)
        {
            return Error(400, L("укажите базовую ветку", "choose the base branch"));
        }

        if (!BranchName.IsValid(baseBranch))
        {
            return Error(400, L("недопустимое имя базовой ветки", "the base branch is not a valid git branch name"));
        }

        var store = new Store(root, _c.Clock);
        if (Count(form["concurrency"] ?? 1) is not { } concurrency)
        {
            return Error(400, L("число сессий — целое, не меньше 1", "the number of sessions is a whole number, at least 1"));
        }

        if (Count(form["review_concurrency"] ?? store.Config()["review_concurrency"]) is not { } reviews)
        {
            return Error(400, L("число ревьюеров — целое, не меньше 1", "the number of reviewers is a whole number, at least 1"));
        }

        if (store.Initialized)
        {
            var cfg = store.Config();
            if (JsonRead.Str(cfg["base_branch"]) != baseBranch)
            {
                store.SetConfig("base_branch", baseBranch);
            }

            if (JsonRead.Str(cfg["concurrency"]) != concurrency.ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                store.SetConfig("concurrency", concurrency);
            }

            if (Count(cfg["review_concurrency"]) != reviews)
            {
                store.SetConfig("review_concurrency", reviews);
            }
        }
        else
        {
            var seams = _c.Seams;
            var command = seams.Executable is { Length: > 0 } exe ? new[] { exe } : null;
            // the panel has no console for the lines of aiflow init: a step that did not go through (the GitHub labels) or
            // that was left for the user (launch.json with comments) is the error of the dialog, and the project is not added
            var failed = new List<string>();
            ProjectSetup.Init(root, store, new SetupTools(seams.Run, command, seams.Which, seams.Gh), baseBranch, concurrency,
                reviews, failed, failed);
            if (failed.Count > 0)
            {
                // the config written by this call goes away: the repository stays "not set up", so the next "Add" runs
                // the whole setup again (the other steps are idempotent) instead of registering it half done
                File.Delete(Path.Combine(store.Runs, "config.json"));
                return Error(400, string.Join("\n", failed));
            }
        }

        register(root);
        _c.Wake();
        return Ok(new JsonObject { ["key"] = PanelLinks.ProjectKey(root) });
    }

    // a whole number of at least 1, or null
    private static int? Count(JsonNode? value) =>
        int.TryParse(JsonRead.Str(value), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture,
            out var count) && count >= 1 ? count : null;
}
