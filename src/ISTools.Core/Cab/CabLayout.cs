using System.Text.RegularExpressions;

namespace ISTools.Core.Cab;

public enum CabLayoutKind
{
    /// <summary>Every file where setup installs it, relative to the drive root: the output folder mirrors <c>C:\</c>.</summary>
    Installed,

    /// <summary>One folder per file group, holding the group's stored paths.</summary>
    ByGroup,

    /// <summary>Stored paths only. Groups with different destinations are merged, so this is not an installed tree.</summary>
    Stored,
}

/// <summary>Decides where each cabinet file goes in an extracted (or repacked-from) directory.</summary>
public sealed partial class CabLayout
{
    /// <summary>InstallShield system folders, as paths relative to the system drive.</summary>
    static readonly Dictionary<string, string> KnownFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WINDIR"] = "Windows",
        ["WINSYSDIR"] = @"Windows\System32",
        ["FONTDIR"] = @"Windows\Fonts",
        ["PROGRAMFILES"] = "Program Files",
        ["COMMONFILES"] = @"Program Files\Common Files",
        ["WINDISK"] = "",
    };

    public CabLayoutKind Kind { get; init; } = CabLayoutKind.Installed;

    /// <summary>
    /// Values for path variables such as <c>TARGETDIR</c> or project variables like <c>Root</c>, without the angle
    /// brackets. A drive prefix is dropped (<c>C:\Gvr</c> means <c>Gvr</c> under the output folder); values may use
    /// other variables. These override the built-in system folders.
    /// </summary>
    public IReadOnlyDictionary<string, string> Variables { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Also write InstallShield's own groups (<c>&lt;Support&gt;</c>, <c>&lt;Engine&gt;</c>, <c>&lt;Disk1&gt;</c>), which setup
    /// uses while it runs and are not part of the installed product.
    /// </summary>
    public bool IncludeSetupFiles { get; init; }

    public static CabLayout Installed { get; } = new();
    public static CabLayout ByGroup { get; } = new() { Kind = CabLayoutKind.ByGroup };
    public static CabLayout Stored { get; } = new() { Kind = CabLayoutKind.Stored };

    [GeneratedRegex("<([^<>]+)>")]
    private static partial Regex VariablePattern();

    public static bool IsSetupGroup(CabFileGroup group) =>
        group.Name.StartsWith("<Support>", StringComparison.OrdinalIgnoreCase)
        || group.Name.StartsWith("<Engine>", StringComparison.OrdinalIgnoreCase)
        || group.Name.StartsWith("<Disk", StringComparison.OrdinalIgnoreCase)
        || group.TargetDirectory is { } t
            && (t.StartsWith("<SUPPORTDIR>", StringComparison.OrdinalIgnoreCase) || t.StartsWith("<DISK1TARGET>", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The directory, relative to the output folder, that <paramref name="file"/> belongs in (its stored directory
    /// included), or null when the layout leaves the file out.
    /// </summary>
    public string? Directory(CabArchive cab, CabFile file, Action<string>? warn = null)
    {
        if (Kind == CabLayoutKind.Stored)
            return file.Directory;

        var group = cab.GroupOf(file);
        if (Kind == CabLayoutKind.ByGroup)
            return Join((group?.Name ?? "_ungrouped").Replace('\\', '_'), file.Directory);

        if (group is null)
        {
            warn?.Invoke($"{file.StoredPath}: file #{file.Index} is in no file group, so its destination is unknown; skipped.");
            return null;
        }
        if (!IncludeSetupFiles && IsSetupGroup(group))
            return null;
        if (group.TargetDirectory is not { Length: > 0 } target)
        {
            warn?.Invoke($"File group \"{group.Name}\" has no recorded destination; its files are under \"{group.Name}\".");
            return Join(group.Name.Replace('\\', '_'), file.Directory);
        }
        return Join(Resolve(target, warn, 0), file.Directory);
    }

    string Resolve(string path, Action<string>? warn, int depth) => VariablePattern().Replace(path, m =>
    {
        string name = m.Groups[1].Value;
        if (Variables.FirstOrDefault(v => v.Key.Trim('<', '>').Equals(name, StringComparison.OrdinalIgnoreCase)) is { Key: not null } given)
            return depth < 16 ? Resolve(DriveRelative(given.Value), warn, depth + 1) : DriveRelative(given.Value);
        if (KnownFolders.TryGetValue(name, out var known))
            return known;
        warn?.Invoke($"<{name}> has no known value, so files installed under it are in \"{name}\"; "
            + $"pass --var {name}=<path> (for example --var {name}=C:) to put them where setup would.");
        return name;
    });

    static string DriveRelative(string value)
    {
        value = value.Replace('/', '\\').Trim();
        if (value.Length >= 2 && value[1] == ':')
            value = value[2..];
        return value;
    }

    static string Join(params string[] parts) =>
        string.Join('\\', parts.SelectMany(p => p.Split('\\', StringSplitOptions.RemoveEmptyEntries)));
}
