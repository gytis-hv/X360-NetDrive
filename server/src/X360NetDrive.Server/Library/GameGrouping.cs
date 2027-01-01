namespace X360NetDrive.Server.Library;

public sealed record GameVersion(string Id, IReadOnlyList<CatalogGame> Discs, bool Ambiguous, int MissingDiscs);
public sealed record GameGroup(string Key, string Title, IReadOnlyList<GameVersion> Versions);

internal static class GameGrouping
{
    public static (CatalogGame[] Games, LibraryDuplicate[] Duplicates) Deduplicate(IReadOnlyList<CatalogGame> catalog)
    {
        var games = new List<CatalogGame>();
        var duplicates = new List<LibraryDuplicate>();
        foreach (var copies in catalog.GroupBy(game => game.ContentIdentity is null
            ? "source:" + game.Id : "god:" + game.ContentIdentity, StringComparer.Ordinal))
        {
            var ordered = copies.OrderBy(game => game.Kind == ItemKind.God ? 0 : 1)
                .ThenBy(game => game.Source, StringComparer.OrdinalIgnoreCase)
                .ThenBy(game => game.Source, StringComparer.Ordinal).ToArray();
            var canonical = ordered[0];
            if (canonical.DiscMediaIds.Length == 0)
                canonical = canonical with
                {
                    DiscMediaIds = ordered.Select(game => game.DiscMediaIds).FirstOrDefault(ids => ids.Length > 0) ?? []
                };
            games.Add(canonical);
            foreach (var duplicate in ordered.Skip(1))
                duplicates.Add(new LibraryDuplicate(duplicate.Source, canonical.Source,
                    "Matching declared GOD payload and execution identity; keeping one canonical source."));
        }
        return (games.ToArray(), duplicates.ToArray());
    }

    public static GameGroup[] Build(IReadOnlyList<CatalogGame> catalog)
    {
        return catalog.GroupBy(GroupKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => new GameGroup(group.Key, group.First().Title, BuildVersions(group.ToArray())))
            .OrderBy(group => group.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.Key, StringComparer.Ordinal).ToArray();
    }

    private static string GroupKey(CatalogGame game) =>
        game.TitleId is WellKnownTitle.Unknown or WellKnownTitle.Installer ? game.Id : $"{game.Platform}\0{game.TitleId}";

    /// <summary>
    /// Splits the games sharing a title into versions. A version is a complete disc set (matched by the
    /// media IDs the executables declare, or by consecutive GOD disc numbers) or a single standalone entry.
    /// </summary>
    private static GameVersion[] BuildVersions(CatalogGame[] games)
    {
        var claimed = new HashSet<CatalogGame>();
        var versions = new List<GameVersion>();
        versions.AddRange(DeclaredDiscSets(games, claimed));
        versions.AddRange(PairedGodDiscSets(games, claimed));
        versions.AddRange(games.Where(game => !claimed.Contains(game))
            .Select(game => new GameVersion(game.Id, [game], game.DiscCount > 1, 0)));
        return versions.OrderBy(version => version.Discs[0].Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(version => version.Id, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Discs whose executables name the same set of media IDs and release version.</summary>
    private static IEnumerable<GameVersion> DeclaredDiscSets(CatalogGame[] games, HashSet<CatalogGame> claimed)
    {
        var eligible = games.Where(HasDiscSet).ToArray();
        claimed.UnionWith(eligible);
        foreach (var set in eligible.GroupBy(SetKey, StringComparer.Ordinal))
        {
            var discs = set.OrderBy(game => game.DiscNumber).ThenBy(game => game.Source, StringComparer.OrdinalIgnoreCase).ToArray();
            if (discs.GroupBy(game => game.MediaId, StringComparer.OrdinalIgnoreCase).Any(copies => copies.Count() > 1))
            {
                // Two copies of one disc: the set cannot be assembled, so each disc stands alone.
                foreach (var game in discs)
                    yield return new GameVersion(game.Id, [game], true, 0);
                continue;
            }
            var first = discs[0];
            int missing = first.DiscMediaIds.Count(id =>
                !discs.Any(disc => string.Equals(disc.MediaId, id.ToString("X8"), StringComparison.OrdinalIgnoreCase)));
            yield return new GameVersion(first.Id, discs, false, missing);
        }
    }

    /// <summary>GOD packages with no declared set that nonetheless form a gap-free, uniquely identified run of discs.</summary>
    private static IEnumerable<GameVersion> PairedGodDiscSets(CatalogGame[] games, HashSet<CatalogGame> claimed)
    {
        var candidates = games.Where(game => !claimed.Contains(game) && game.Kind == ItemKind.God && game.DiscCount > 1);
        var found = new List<GameVersion>();
        foreach (var set in candidates.GroupBy(game => (game.Version, game.DiscCount)))
        {
            var discs = set.OrderBy(game => game.DiscNumber).ToArray();
            if (discs.Length != set.Key.DiscCount ||
                !discs.Select(game => (int)game.DiscNumber).SequenceEqual(Enumerable.Range(1, discs.Length)) ||
                discs.Any(game => game.MediaId is null) ||
                discs.Select(game => game.MediaId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != discs.Length)
                continue;
            found.Add(new GameVersion(discs[0].Id, discs, false, 0));
        }
        foreach (var version in found)
            claimed.UnionWith(version.Discs);
        return found;
    }

    private static bool HasDiscSet(CatalogGame game) =>
        game.DiscMediaIds.Length > 1 && game.DiscMediaIds.All(id => id != 0) &&
        game.DiscMediaIds.Distinct().Count() == game.DiscMediaIds.Length &&
        game.MediaId is not null && game.DiscMediaIds.Any(id =>
            string.Equals(game.MediaId, id.ToString("X8"), StringComparison.OrdinalIgnoreCase));

    private static string SetKey(CatalogGame game) =>
        $"{game.Version:X8}:{string.Join(",", game.DiscMediaIds.Select(id => id.ToString("X8")))}";
}
