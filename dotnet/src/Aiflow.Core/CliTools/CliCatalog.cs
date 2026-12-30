namespace Aiflow.Core.CliTools;

/// <summary>The states of a CLI in the panel.</summary>
public static class CliStates
{
    /// <summary>Found, answers, signed in (or the login is not checked).</summary>
    public const string Ok = "ok";

    /// <summary>Found, but the login check says it is not signed in.</summary>
    public const string Login = "login";

    /// <summary>Not found on this machine.</summary>
    public const string Missing = "missing";

    /// <summary>Found, but the version probe failed or did not answer in time.</summary>
    public const string Error = "error";

    /// <summary>Found and disabled: aiflow does not run it.</summary>
    public const string Off = "off";
}

/// <summary>Shared CLI identifier prefixes and role constants.</summary>
public static class CliCatalog
{
    /// <summary>The prefix of the id of a CLI the user added.</summary>
    public const string CustomPrefix = "custom-";

    /// <summary>The reviewer role: one non-interactive run of any CLI.</summary>
    public const string Reviewer = "reviewer";

    /// <summary>The name of a role in a refusal.</summary>
    public static string RoleName(string role) => RoleNames.Of(role);
}
