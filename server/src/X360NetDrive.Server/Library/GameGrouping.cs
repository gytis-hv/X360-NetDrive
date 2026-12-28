namespace X360NetDrive.Server.Library;

public sealed record GameVersion(string Id, IReadOnlyList<SelectableGame> Discs, bool Ambiguous, int MissingDiscs);
public sealed record GameGroup(string Key, string Title, IReadOnlyList<GameVersion> Versions);

internal static class GameGrouping
{
    public static (SelectableGame[] Games, LibraryDuplicate[] Duplicates) Deduplicate(IReadOnlyList<SelectableGame> catalog)
    {
        var games = new List<SelectableGame>();
        var duplicates = new List<LibraryDuplicate>();
        foreach (var copies in catalog.GroupBy(game => game.ContentIdentity is null
            ? "source:" + game.Id : "god:" + game.ContentIdentity, StringComparer.Ordinal))
        {
            var ordered = copies.OrderBy(game => game.Kind == "god" ? 0 : 1)
                .ThenBy(game => game.Source, StringComparer.OrdinalIgnoreCase)
                .ThenBy(game => game.Source, StringComparer.Ordinal).ToArray();
            var canonical = ordered[0];
            if (canonical.DiscMediaIds.Length == 0)
                canonical = canonical with
                {
                    DiscMediaIds = ordered.Select(game => game.DiscMediaIds).FirstOrDefault(ids => ids.Length > 0) ?? []
                };
            if (ordered.Any(game => game.ContentOnly))
                canonical = canonical with { ContentOnly = true };
            games.Add(canonical);
            foreach (var duplicate in ordered.Skip(1))
                duplicates.Add(new LibraryDuplicate(duplicate.Source, canonical.Source,
                    "Matching declared GOD payload and execution identity; keeping one canonical source."));
        }
        return (games.ToArray(), duplicates.ToArray());
    }

    public static GameGroup[] Build(IReadOnlyList<SelectableGame> catalog, bool matchGodDiscs = false)
    {
        return catalog.Where(game => !game.ContentOnly)
            .GroupBy(GroupKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => new GameGroup(group.Key, group.First().Title, BuildVersions(group.ToArray(), catalog, matchGodDiscs)))
            .OrderBy(group => group.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.Key, StringComparer.Ordinal).ToArray();
    }

    private static string GroupKey(SelectableGame game) =>
        game.TitleId is "00000000" or "FFED2000" ? game.Id : $"{game.Platform}\0{game.TitleId}";

    private static GameVersion[] BuildVersions(SelectableGame[] games, IReadOnlyList<SelectableGame> catalog, bool matchGodDiscs)
    {
        var result = new List<GameVersion>();
        var eligible = games.Where(HasDiscSet).ToHashSet();
        foreach (var set in eligible.GroupBy(SetKey, StringComparer.Ordinal))
        {
            var discs = set.OrderBy(game => game.DiscNumber).ThenBy(game => game.Source, StringComparer.OrdinalIgnoreCase).ToArray();
            if (discs.GroupBy(game => game.MediaId, StringComparer.OrdinalIgnoreCase).Any(copies => copies.Count() > 1))
            {
                result.AddRange(discs.Select(game => new GameVersion(game.Id, [game], true, 0)));
                continue;
            }
            var first = discs[0];
            var installedIds = catalog.Where(game => game.ContentOnly && GroupKey(game) == GroupKey(first) &&
                HasDiscSet(game) && SetKey(game) == set.Key)
                .Select(game => game.MediaId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int missing = first.DiscMediaIds.Count(id =>
                !discs.Any(disc => string.Equals(disc.MediaId, id.ToString("X8"), StringComparison.OrdinalIgnoreCase)) &&
                !installedIds.Contains(id.ToString("X8")));
            result.Add(new GameVersion(first.Id, discs, false, missing));
        }
        var pairedGod = new HashSet<SelectableGame>();
        if (matchGodDiscs)
            foreach (var set in games.Where(game => !eligible.Contains(game) && game.Kind == "god" && game.DiscCount > 1)
                .GroupBy(game => (game.Version, game.DiscCount)))
            {
                var discs = set.OrderBy(game => game.DiscNumber).ToArray();
                if (discs.Length != set.Key.DiscCount ||
                    !discs.Select(game => (int)game.DiscNumber).SequenceEqual(Enumerable.Range(1, discs.Length)) ||
                    discs.Any(game => game.MediaId is null) ||
                    discs.Select(game => game.MediaId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != discs.Length)
                    continue;
                pairedGod.UnionWith(discs);
                result.Add(new GameVersion(discs[0].Id, discs, false, 0));
            }
        result.AddRange(games.Where(game => !eligible.Contains(game) && !pairedGod.Contains(game))
            .Select(game => new GameVersion(game.Id, [game], game.DiscCount > 1, 0)));
        return result.OrderBy(version => version.Discs[0].Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(version => version.Id, StringComparer.Ordinal).ToArray();
    }

    private static bool HasDiscSet(SelectableGame game) =>
        game.DiscMediaIds.Length > 1 && game.DiscMediaIds.All(id => id != 0) &&
        game.DiscMediaIds.Distinct().Count() == game.DiscMediaIds.Length &&
        game.MediaId is not null && game.DiscMediaIds.Any(id =>
            string.Equals(game.MediaId, id.ToString("X8"), StringComparison.OrdinalIgnoreCase));

    private static string SetKey(SelectableGame game) =>
        $"{game.Version:X8}:{string.Join(",", game.DiscMediaIds.Select(id => id.ToString("X8")))}";
}
