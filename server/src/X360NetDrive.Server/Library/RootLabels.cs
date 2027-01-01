namespace X360NetDrive.Server.Library;

/// <summary>
/// The folders a library is read from. One is the usual case, and its sources are named by their path under it.
/// With several (a library spread over more than one disk) each root gets a label, a short name that begins the name
/// of everything found under it, so two disks that both hold <c>Halo 3/Halo 3.iso</c> stay apart in warnings and on the
/// library page.
/// </summary>
internal static class RootLabels
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Returns each root as a full path with its label (null when there is just one root). Refuses none, the same folder
    /// twice, and a folder inside another: the images in it would be indexed twice.
    /// </summary>
    public static IReadOnlyList<(string Path, string? Label)> Prepare(IReadOnlyList<string> roots)
    {
        if (roots.Count == 0)
            throw new ArgumentException("At least one library root is needed.", nameof(roots));
        var full = roots.Select(Normalize).ToArray();
        for (int index = 0; index < full.Length; index++)
            for (int other = 0; other < full.Length; other++)
            {
                if (index == other)
                    continue;
                if (string.Equals(full[index], full[other], PathComparison))
                {
                    if (index < other)
                        throw new ArgumentException($"--library-root {full[index]} was given more than once.");
                }
                else if (IsInside(full[index], full[other]))
                    throw new ArgumentException($"--library-root {full[index]} is inside {full[other]}; its images would be indexed twice.");
            }
        if (full.Length == 1)
            return [(full[0], null)];
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prepared = new List<(string, string?)>(full.Length);
        foreach (string root in full)
        {
            string label = LabelOf(root), candidate = label;
            for (int number = 2; !used.Add(candidate); number++)
                candidate = $"{label}-{number}";
            prepared.Add((root, candidate));
        }
        return prepared;
    }

    /// <summary>The name of something found under a root: its path under the root, with the root's label in front if it has one.</summary>
    public static string Name(string? label, string relative) => label is null ? relative : $"{label}/{relative}";

    private static string Normalize(string root)
    {
        string full = Path.GetFullPath(root);
        string top = Path.GetPathRoot(full) ?? "";
        return full.Length > top.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    private static bool IsInside(string path, string folder)
    {
        string prefix = folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, PathComparison);
    }

    /// <summary>The folder's name; a whole drive (<c>G:\</c>) is its letter.</summary>
    private static string LabelOf(string root)
    {
        string name = Path.GetFileName(root);
        if (name.Length > 0)
            return name;
        string top = Path.GetPathRoot(root) ?? "";
        return top.Length >= 2 && top[1] == ':' ? top[..1].ToUpperInvariant() : "root";
    }
}
