using Aiflow.Core.CliTools;
using static Aiflow.Core.Lang;

namespace Aiflow.Core;

/// <summary>
/// The access levels of an agent of an app plugin, and which agent CLI keeps them. <see cref="Read"/>: it reads its working
/// copy and calls the tools of its run, nothing else. <see cref="Write"/>: the rights of a worker in its working copy, with
/// the tools of its run.
/// </summary>
public static class AgentAccess
{
    public const string Read = "read";
    public const string Write = "write";

    /// <summary>Why the CLI <paramref name="tool"/> cannot run an agent with the level <paramref name="access"/>; null: it can.</summary>
    public static string? Refusal(string tool, string? access)
    {
        if (access is not (Read or Write))
        {
            return L($"неизвестный уровень прав агента: {access}", $"unknown access level of the agent: {access}");
        }

        if (CliRegistry.Current.Find(tool) is { } pluginCli)
        {
            if (pluginCli.AgentAccess.Contains(access, StringComparer.Ordinal))
            {
                return null;
            }

            var display = pluginCli.DisplayName();
            return access == Read
                ? L($"{display} не подходит агенту, который только читает: нет подтверждения, что командная строка у него закрыта",
                    $"{display} does not fit an agent that only reads: it is not confirmed that its shell is closed")
                : L($"{display} не поддерживает уровень доступа «{access}»",
                    $"{display} does not support access level \"{access}\"");
        }

        if (CliCatalog.Find(tool) is not { } spec)
        {
            return tool.StartsWith(CliCatalog.CustomPrefix, StringComparison.Ordinal)
                ? L($"свой CLI «{tool}» не запускает агентов плагинов: ему нельзя дать инструменты запуска",
                    $"the own CLI “{tool}” does not run agents of plugins: it cannot get the tools of a run")
                : L($"этот aiflow не знает CLI «{tool}»", $"this aiflow does not know the CLI “{tool}”");
        }

        if (access == Write)
        {
            return null;
        }

        return tool switch
        {
            CliCatalog.Claude or CliCatalog.Opencode => null,
            CliCatalog.Codex => L("Codex не подходит агенту, который только читает: в его режиме чтения есть командная строка, и он читает весь диск",
                "Codex does not fit an agent that only reads: its read-only mode has a shell and reads the whole disk"),
            _ => L($"{spec.Name} не подходит агенту, который только читает: нет подтверждения, что командная строка у него закрыта",
                $"{spec.Name} does not fit an agent that only reads: it is not confirmed that its shell is closed"),
        };
    }
}
