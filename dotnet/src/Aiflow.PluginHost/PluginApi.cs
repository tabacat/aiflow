using System.Globalization;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>
/// The version of the plugin API, <c>major.minor</c>. Within a major the contracts only grow, so a plugin runs when its
/// major is the one of the app and its minor is not newer.
/// </summary>
public readonly record struct PluginApi(int Major, int Minor)
{
    /// <summary>The API of this app. The major is also the assembly version of the contracts (<c>Contract.props</c>).</summary>
    public static readonly PluginApi Current = new(1, 5);

    /// <summary>Reads <c>1.0</c>; false for anything else.</summary>
    public static bool TryParse(string? text, out PluginApi api)
    {
        api = default;
        var parts = (text ?? string.Empty).Split('.');
        if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return false;
        }

        api = new PluginApi(major, minor);
        return true;
    }

    /// <summary>Why a plugin built for this API does not run in an app with <paramref name="app"/>, and which side to update; null: it runs.</summary>
    public string? Problem(PluginApi app)
    {
        if (Major == app.Major && Minor <= app.Minor)
        {
            return null;
        }

        var what = L($"Плагин собран для API {this}, в этом aiflow — {app}. ", $"The plugin is built for the API {this}, this aiflow has {app}. ");
        return what + (Major < app.Major ? L("Нужна новая версия плагина.", "The plugin has to be updated.") : L("Обновите aiflow.", "Update aiflow."));
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}");
}
