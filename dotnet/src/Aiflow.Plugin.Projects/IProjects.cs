namespace Aiflow.Plugin.Projects;

/// <summary>The projects of aiflow on this computer (the right <c>projects</c>).</summary>
public interface IProjects
{
    /// <summary>All projects, in the order in which the user added them.</summary>
    Task<IReadOnlyList<ProjectInfo>> ListAsync(CancellationToken cancellationToken = default);
}

/// <summary>A project of aiflow.</summary>
public sealed record ProjectInfo
{
    /// <summary>The key of the project; every other call names a project by it. It follows from the folder.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>The name for a person: the name of the folder. Two projects can have the same.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>The full path of the repository.</summary>
    public string Folder { get; init; } = string.Empty;
}
