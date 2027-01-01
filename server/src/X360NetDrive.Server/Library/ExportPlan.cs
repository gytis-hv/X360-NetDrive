namespace X360NetDrive.Server.Library;

/// <summary>
/// Decides what the volume exposes: everything that was scanned, except a second copy of a package
/// already in the catalog and any source whose package path another source already provides.
/// Nothing is left for the user to choose.
/// </summary>
internal static class ExportPlan
{
    /// <summary>
    /// Returns the items to expose, in scan order, and an exclusion for every source that lost a package
    /// path. When two sources claim one path, a ready-made GOD package wins over loose content, which wins
    /// over a GOD view generated from an ISO; within a kind the source that sorts first wins.
    /// </summary>
    public static (LibraryItem[] Included, ExcludedSource[] Conflicts) Resolve(IReadOnlyList<LibraryItem> items,
        IReadOnlySet<(string Kind, string Source)> duplicates)
    {
        var owners = new Dictionary<string, LibraryItem>(StringComparer.OrdinalIgnoreCase);
        var rejected = new HashSet<(string Kind, string Source)>();
        var conflicts = new List<ExcludedSource>();
        var candidates = items.Where(item => !duplicates.Contains(item.Key))
            .OrderBy(item => Rank(item.Kind))
            .ThenBy(item => item.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Source, StringComparer.Ordinal);
        foreach (var item in candidates)
        {
            if (item.Paths.FirstOrDefault(owners.ContainsKey) is { } taken)
            {
                rejected.Add(item.Key);
                conflicts.Add(new ExcludedSource(item.Source,
                    $"Package path {taken} is already provided by {owners[taken].Source}; one source is exposed for each path."));
                continue;
            }
            foreach (var path in item.Paths)
                owners.Add(path, item);
        }
        var included = items.Where(item => !duplicates.Contains(item.Key) && !rejected.Contains(item.Key)).ToArray();
        return (included, conflicts.ToArray());
    }

    private static int Rank(string kind) => kind switch
    {
        ItemKind.God => 0,
        ItemKind.Content => 1,
        _ => 2
    };
}
