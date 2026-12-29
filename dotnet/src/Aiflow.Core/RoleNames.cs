namespace Aiflow.Core;

/// <summary>Localized display names of task and session roles, independent of CLI catalogues.</summary>
public static class RoleNames
{
    /// <summary>The localized name of <paramref name="role"/>.</summary>
    public static string Of(string role) => role switch
    {
        "planner" => Lang.L("планировщик", "planner"),
        "designer" => Lang.L("дизайнер", "designer"),
        "worker" => Lang.L("исполнитель", "worker"),
        "discuss" => Lang.L("обсуждение идеи", "idea discussion"),
        "ask" => Lang.L("вопрос о коде", "question about the code"),
        "coordinator" => Lang.L("координатор", "coordinator"),
        "goal" => Lang.L("цель", "goal"),
        "reviewer" => Lang.L("ревьюер", "reviewer"),
        TaskStates.AgentKind => Lang.L("агент плагина", "plugin agent"),
        _ => role,
    };
}
