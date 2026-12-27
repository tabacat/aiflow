namespace Aiflow.PluginHost.Tests;

public sealed class InspectorTests : IDisposable
{
    private readonly Packages _packages = new();

    public void Dispose() => _packages.Dispose();

    private static PackageFindings Inspect(string folder, params string[] rights) =>
        PackageInspector.Inspect(folder, Packages.Manifest("Acme.dll", rights), PluginRights.App);

    private string Folder(params Type[] uses)
    {
        Packages.Emit(_packages.Dir, "Acme", uses);
        return _packages.Dir;
    }

    private static void AddPage(string folder)
    {
        Directory.CreateDirectory(Path.Combine(folder, "tab"));
        File.WriteAllText(Path.Combine(folder, "tab", "index.html"), "<!doctype html>");
    }

    [Fact]
    public void The_test_plugin_is_well_and_reaches_files()
    {
        var manifest = PluginManifest.Read(Packages.Built);

        var findings = PackageInspector.Inspect(Packages.Built, manifest, PluginRights.App);

        Assert.Empty(findings.Problems);
        Assert.Contains("files", findings.Touches);
        Assert.DoesNotContain("processes", findings.Touches);
    }

    /// <summary>The rights and an interface of the one assembly that each opens.</summary>
    public static TheoryData<string, Type> Contracts => new()
    {
        { "secrets", typeof(Plugin.Secrets.ISecrets) },
        { "projects", typeof(Plugin.Projects.IProjects) },
        { "tasks.read", typeof(Plugin.Tasks.ITasks) },
        { "tasks.create", typeof(Plugin.Tasks.Create.ITaskQueue) },
        { "events", typeof(Plugin.Events.IEvents) },
        { "notifications", typeof(Plugin.Notifications.INotifications) },
        { "tab", typeof(Plugin.Tab.ITab) },
        { "plans.approve", typeof(Plugin.Plans.Approve.IPlanApproval) },
        { "paths.allow", typeof(Plugin.Paths.Allow.IProtectedPaths) },
        { "merge", typeof(Plugin.Merge.IMerge) },
        { "settings.security", typeof(Plugin.Settings.Security.ISecuritySettings) },
        { "agents.tools", typeof(Plugin.Agents.Tools.IAgentTools) },
    };

    [Theory]
    [MemberData(nameof(Contracts))]
    public void A_contract_without_its_right_is_named_with_the_right(string right, Type contract)
    {
        var folder = Folder(contract);
        AddPage(folder);

        var problem = Assert.Single(Inspect(folder, [.. Packages.Rights.Except([right])]).Problems);

        Assert.Contains(contract.Assembly.GetName().Name!, problem, StringComparison.Ordinal);
        Assert.Matches($"[«\"]{right}[»\"]", problem);
        Assert.Empty(Inspect(folder, right).Problems);
    }

    [Fact]
    public void A_right_needs_the_api_that_brought_it()
    {
        PackageFindings Old(params string[] rights) =>
            PackageInspector.Inspect(Folder(), Packages.Manifest("Acme.dll", rights) with { Api = new PluginApi(1, 0) }, PluginRights.App);

        Assert.Empty(Old("secrets").Problems);
        var problem = Assert.Single(Old("secrets", "events").Problems);
        Assert.Contains("events", problem, StringComparison.Ordinal);
        Assert.Contains("1.1", problem, StringComparison.Ordinal);
        Assert.Contains("1.2", Assert.Single(Old("agents.tools").Problems), StringComparison.Ordinal);
        Assert.All(Packages.Critical, right =>
        {
            Assert.Contains("1.3", Assert.Single(Old(right).Problems), StringComparison.Ordinal);
            Assert.True(PluginRights.App.Find(right)!.Critical);
        });
    }

    [Theory]
    [InlineData("{package}/tools/run.sh", null)]
    [InlineData("--file={package}\\tools\\run.sh", null)]
    [InlineData("{package}", null)]
    [InlineData("--now", null)]
    [InlineData("{package}/tools/lost.sh", "lost.sh")]
    [InlineData("{package}/../other/run.sh", "other/run.sh")]
    public void The_files_of_a_script_are_in_the_package_for_both_systems(string part, string? named)
    {
        var folder = Folder();
        Directory.CreateDirectory(Path.Combine(folder, "tools"));
        File.WriteAllText(Path.Combine(folder, "tools", "run.sh"), "exit 0");
        foreach (var windows in new[] { false, true })
        {
            string[] script = ["sh", part];
            var tool = new PluginTool("run", "Runs", false, null, false, 60, windows ? null : script, windows ? script : null);
            var problems = PackageInspector.Inspect(folder, Packages.Manifest("Acme.dll", "agents.tools") with { Tools = [tool] }, PluginRights.App).Problems;

            Assert.Equal(named is null ? 0 : 1, problems.Count);
            Assert.All(problems, p => Assert.Contains(named!, p, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void The_right_to_a_tab_and_the_page_go_together()
    {
        var folder = Folder(typeof(Plugin.Tab.ITab));
        Assert.Matches("[«\"]tab[»\"]", Assert.Single(Inspect(folder).Problems));
        Assert.Contains("tab/index.html", Assert.Single(Inspect(folder, "tab").Problems), StringComparison.Ordinal);

        AddPage(folder);
        Assert.Empty(Inspect(folder, "tab").Problems);
    }

    [Fact]
    public void A_library_of_the_package_is_checked_too()
    {
        var folder = Folder();
        Packages.Emit(Path.Combine(folder, "lib"), "Acme.Hidden", typeof(Plugin.Secrets.ISecrets));

        Assert.Contains("Acme.Hidden.dll", Assert.Single(Inspect(folder).Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void The_base_contract_needs_no_right() => Assert.Empty(Inspect(Folder(typeof(Plugin.IPluginLog))).Problems);

    [Fact]
    public void An_unknown_right_asks_for_a_newer_aiflow() =>
        Assert.Contains("acme.future", Assert.Single(Inspect(Folder(), "acme.future").Problems), StringComparison.Ordinal);

    [Fact]
    public void A_contract_inside_the_package_is_refused_also_under_another_file_name()
    {
        var folder = Folder();
        var contract = typeof(Plugin.IAppPlugin).Assembly.Location;
        File.Copy(contract, Path.Combine(folder, "Aiflow.Plugin.dll"));
        File.Copy(contract, Path.Combine(folder, "innocent.bin"));

        var problems = Inspect(folder).Problems;

        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, p => p.Contains("innocent.bin", StringComparison.Ordinal));
    }

    [Fact]
    public void No_entry_and_a_damaged_dll_are_problems()
    {
        File.WriteAllText(Path.Combine(_packages.Dir, "Broken.dll"), "MZ and nothing more");

        var problems = Inspect(_packages.Dir).Problems;

        Assert.Contains(problems, p => p.Contains("Acme.dll", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("Broken.dll", StringComparison.Ordinal));
    }

    [Fact]
    public void What_the_code_reaches_comes_from_its_types()
    {
        Assert.Equal(["network", "files", "processes"],
            Inspect(Folder(typeof(HttpClient), typeof(FileStream), typeof(System.Diagnostics.Process), typeof(Stream))).Touches);
    }

    [Fact]
    public void Code_that_reaches_nothing_and_a_native_library()
    {
        var folder = Folder(typeof(Stream), typeof(List<int>));
        Assert.Empty(Inspect(folder).Touches);

        File.WriteAllBytes(Path.Combine(folder, "libacme.so"), [0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1]);
        Assert.Equal(["native"], Inspect(folder).Touches);
    }
}
