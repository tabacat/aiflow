using System.Reflection;
using System.Text.Json.Nodes;

namespace Aiflow.PluginHost.Tests;

public sealed class LoadContextTests : IDisposable
{
    private readonly Packages _packages = new();

    public void Dispose() => _packages.Dispose();

    private PluginLoadContext Context(params string[] rights)
    {
        Packages.Emit(_packages.Dir, "Acme");
        return new PluginLoadContext(Path.Combine(_packages.Dir, "Acme.dll"), rights, PluginRights.App);
    }

    private static string Refusal(PluginLoadContext context, string assembly) =>
        PluginLoadException.TextOf(Assert.ThrowsAny<Exception>(() => context.LoadFromAssemblyName(new AssemblyName(assembly))));

    [Fact]
    public void A_granted_contract_is_the_one_of_the_app()
    {
        var context = Context("secrets");

        Assert.Same(typeof(Plugin.IAppPlugin).Assembly, context.LoadFromAssemblyName(new AssemblyName("Aiflow.Plugin")));
        Assert.Same(typeof(Plugin.Secrets.ISecrets).Assembly, context.LoadFromAssemblyName(new AssemblyName("Aiflow.Plugin.Secrets")));
    }

    [Theory]
    [MemberData(nameof(InspectorTests.Contracts), MemberType = typeof(InspectorTests))]
    public void A_contract_without_its_right_is_refused_with_the_name_of_the_right(string right, Type contract)
    {
        var assembly = contract.Assembly.GetName().Name!;

        Assert.Matches($"[«\"]{right}[»\"]", Refusal(Context([.. Packages.Rights.Except([right])]), assembly));
        Assert.Same(contract.Assembly, Context(right).LoadFromAssemblyName(new AssemblyName(assembly)));
    }

    [Theory]
    [InlineData("Aiflow.Plugin.Future")]
    [InlineData("Aiflow.Core")]
    [InlineData("Aiflow.PluginHost")]
    [InlineData("YamlDotNet")]
    public void Other_assemblies_of_the_app_are_refused(string assembly) =>
        Assert.Contains(assembly, Refusal(Context("secrets"), assembly), StringComparison.Ordinal);

    [Fact]
    public void A_contract_of_the_package_never_takes_the_place_of_that_of_the_app()
    {
        var context = Context();
        Packages.Emit(_packages.Dir, "Aiflow.Plugin");

        Assert.Same(typeof(Plugin.IAppPlugin).Assembly, context.LoadFromAssemblyName(new AssemblyName("Aiflow.Plugin")));
    }

    [Theory]
    [InlineData("Aiflow.Core")]
    [InlineData("Aiflow.Acme")]
    public void The_package_may_have_a_library_of_any_other_name(string assembly)
    {
        var context = Context();
        Packages.Emit(_packages.Dir, assembly);

        Assert.Equal(Path.Combine(_packages.Dir, assembly + ".dll"), context.LoadFromAssemblyName(new AssemblyName(assembly)).Location);
    }

    [Theory]
    [InlineData("System.Text.Json")]
    [InlineData("Microsoft.AspNetCore.Http.Abstractions")]
    public void Dotnet_comes_from_the_app(string assembly) =>
        Assert.Same(Assembly.Load(assembly), Context().LoadFromAssemblyName(new AssemblyName(assembly)));

    [Fact]
    public void The_test_plugin_uses_its_own_copy_of_a_library_that_the_app_has_too()
    {
        var plugin = PluginLoader.Load(Packages.Built, Packages.TestPlugin, Packages.Rights, PluginRights.App);

        var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(plugin.GetType().Assembly)!;
        var yaml = context.LoadFromAssemblyName(new AssemblyName("YamlDotNet"));
        Assert.StartsWith(Packages.Built, yaml.Location, StringComparison.OrdinalIgnoreCase);
        Assert.NotSame(Assembly.Load("YamlDotNet"), yaml);
    }

    [Theory]
    [InlineData("secrets")]
    [InlineData("tab")]
    public void A_plugin_does_not_load_without_a_right_that_it_uses(string missing)
    {
        var error = Assert.Throws<PluginLoadException>(() =>
            PluginLoader.Load(Packages.Built, Packages.TestPlugin, [.. Packages.Rights.Except([missing])], PluginRights.App));

        Assert.Matches($"[«\"]{missing}[»\"]", error.Message);
    }

    [Fact]
    public void A_dll_without_a_plugin_is_refused()
    {
        Packages.Emit(_packages.Dir, "Acme");

        var error = Assert.Throws<PluginLoadException>(() => PluginLoader.Load(_packages.Dir, "Acme.dll", [], PluginRights.App));

        Assert.Contains("IAppPlugin", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_check_starts_and_stops_the_plugin()
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());

        Assert.Equal(0, PluginCheck.Run(Packages.Built, stdout, stderr));

        Assert.Contains("plugin: ok acme-test 1.0.0", stdout.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Theory]
    [InlineData("no-handler", 0, "")]
    [InlineData("throw", 1, "api/")]
    public void The_check_asks_for_the_page_and_the_plugin(string mode, int code, string reason)
    {
        var package = _packages.Copy("tab");
        File.WriteAllText(Path.Combine(package, "mode"), mode);
        var (stdout, stderr) = (new StringWriter(), new StringWriter());

        Assert.Equal(code, PluginCheck.Run(package, stdout, stderr));

        Assert.Contains(reason, stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal(mode == "throw", stdout.ToString().Contains("the board is closed", StringComparison.Ordinal));
        Assert.Contains("goodbye", stdout.ToString(), StringComparison.Ordinal); // a plugin that was started is always stopped
    }

    [Fact]
    public void The_check_names_a_missing_page()
    {
        var package = _packages.Copy("nopage");
        File.Delete(Path.Combine(package, "tab", "index.html"));
        var stderr = new StringWriter();

        Assert.Equal(1, PluginCheck.Run(package, TextWriter.Null, stderr));

        Assert.Contains("tab/index.html", stderr.ToString(), StringComparison.Ordinal);
    }

    private (int Code, string Out, string Error) Check(string package, string? tool = null, string? input = null)
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        string? file = null;
        if (input is not null)
        {
            File.WriteAllText(file = Path.Combine(_packages.Dir, "input.json"), input);
        }

        return (PluginCheck.Run(package, stdout, stderr, tool, file), stdout.ToString(), stderr.ToString());
    }

    [Theory]
    [InlineData("idea", null, 0, "\nidea\n")]
    [InlineData("idea", """{"do":"fail"}""", 1, "there is no such idea")]
    [InlineData("publish", """{"title":"Забор"}""", 0, """{"title":"Забор"}""")]
    [InlineData("publish", "[1]", 1, "input.json")]
    [InlineData("lost", null, 1, "lost")]
    public void The_check_calls_one_tool_and_prints_the_answer(string tool, string? input, int code, string says)
    {
        var result = Check(Packages.Built, tool, input);

        Assert.Equal(code, result.Code);
        Assert.Contains(says, code == 0 ? result.Out : result.Error, StringComparison.Ordinal);
        Assert.Equal(code == 0, result.Out.Contains("plugin: ok", StringComparison.Ordinal));
        Assert.Equal(input == "[1]" || tool == "lost", !result.Out.Contains("goodbye", StringComparison.Ordinal));
    }

    [Fact]
    public void The_check_names_a_tool_without_a_method_and_a_missing_script()
    {
        var method = Check(_packages.Copy("lost", m => m["tools"]!.AsArray().Add(new JsonObject { ["name"] = "lost", ["description"] = "Lost", ["access"] = "read" })));
        Assert.Equal(1, method.Code);
        Assert.Contains("lost", method.Error, StringComparison.Ordinal);

        var package = _packages.Copy("noscript");
        File.Delete(Path.Combine(package, "tools", "publish.sh"));
        var script = Check(package);
        Assert.Equal(1, script.Code);
        Assert.Contains("tools/publish.sh", script.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_check_prints_a_run_and_refuses_one_that_the_manifest_does_not_have()
    {
        var package = _packages.Copy("run");
        File.WriteAllText(Path.Combine(package, "mode"), "run");
        var good = Check(package);
        Assert.True(good.Code == 0, good.Error);
        Assert.Contains("[check] ", good.Out, StringComparison.Ordinal);
        Assert.Contains("Look at the ideas (run-1)", good.Out, StringComparison.Ordinal);

        var other = _packages.Copy("other", m => m["agents"]![0]!["name"] = "writer");
        File.WriteAllText(Path.Combine(other, "mode"), "run");
        var refused = Check(other);
        Assert.Equal(1, refused.Code);
        Assert.Contains("reader", refused.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_check_names_the_agent_with_a_problem()
    {
        var nowhere = Check(_packages.Copy("nowhere", m => m["agents"]![0]!["runs_on"] = new JsonArray(new JsonObject { ["cli"] = "codex" }))); // it cannot only read
        Assert.True(nowhere.Code == 0, nowhere.Error);
        Assert.Contains("[check] ", nowhere.Out, StringComparison.Ordinal);
        Assert.Contains("reader", nowhere.Out, StringComparison.Ordinal);

        var package = _packages.Copy("noschema");
        File.WriteAllText(Path.Combine(package, "agents", "reader.schema.json"), """{"uniqueItems":true}""");
        var schema = Check(package);
        Assert.Equal(1, schema.Code);
        Assert.Contains("uniqueItems", schema.Error, StringComparison.Ordinal);

        var method = Check(_packages.Copy("nomethod", m => m["checks"]!.AsArray().Add(new JsonObject { ["name"] = "lost", ["description"] = "Lost" })));
        Assert.Equal(1, method.Code);
        Assert.Contains("lost", method.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_check_names_the_missing_right_and_an_other_api()
    {
        var stderr = new StringWriter();
        Assert.Equal(1, PluginCheck.Run(_packages.Copy("noright", m => m["rights"]!.AsArray().RemoveAt(0)), TextWriter.Null, stderr));
        Assert.Contains("secrets", stderr.ToString(), StringComparison.Ordinal);

        stderr = new StringWriter();
        Assert.Equal(1, PluginCheck.Run(_packages.Copy("newer", m => m["api"] = "2.0"), TextWriter.Null, stderr));
        Assert.Contains("2.0", stderr.ToString(), StringComparison.Ordinal);
    }
}
