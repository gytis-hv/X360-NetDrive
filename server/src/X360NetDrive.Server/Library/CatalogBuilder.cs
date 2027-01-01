using X360NetDrive.Server.God;

namespace X360NetDrive.Server.Library;

/// <summary>Projects scanned library items into the catalog of games the library page lists.</summary>
internal static class CatalogBuilder
{
    private const string NoMedia = "00000000";

    public static CatalogGame[] Build(IReadOnlyList<LibraryItem> items)
    {
        var contentPackages = items.OfType<ContentItem>().Select(item => item.Package)
            .Select(package => (Package: package, Location: package.Location))
            .Where(item => !item.Location.IsGame)
            .ToLookup(item => item.Location.TitleId, item => item.Package, StringComparer.OrdinalIgnoreCase);
        var catalog = new List<CatalogGame>();
        foreach (var item in items)
        {
            var draft = item switch
            {
                IsoItem iso => FromIso(iso.Game),
                GodItem god => FromGod(god.Package),
                ContentItem content => FromContent(content.Package),
                _ => throw new InvalidOperationException($"Unknown library item: {item.GetType().Name}")
            };
            if (draft is not null)
                catalog.Add(draft.Value.Finish(item, contentPackages));
        }

        if (catalog.Select(game => game.Id).Distinct(StringComparer.Ordinal).Count() != catalog.Count)
            throw new InvalidDataException("Library contains duplicate game identifiers.");
        return catalog.ToArray();
    }

    /// <summary>Everything needed to build a <see cref="CatalogGame"/> before display metadata is applied.</summary>
    private record struct Draft(string Title, string TitleId, string Platform = "Xbox 360", string? MediaId = null,
        byte DiscNumber = 0, byte DiscCount = 0, long? SourceBytes = null, string? Region = null, string? Rating = null,
        uint Version = 0, uint[]? DiscMediaIds = null, string? ContentIdentity = null,
        PackageDisplayMetadata? Display = null, byte[]? Icon = null)
    {
        public CatalogGame Finish(LibraryItem item, ILookup<string, ImportedContent> contentPackages)
        {
            var draft = this;
            if (draft.Display is { } display)
                draft = draft with
                {
                    MediaId = NullIfNoMedia(display.MediaId),
                    DiscNumber = display.DiscNumber,
                    DiscCount = display.DiscCount,
                    Icon = display.Icon,
                    Version = display.Version
                };
            return new CatalogGame(MakeId(item), draft.Title, draft.TitleId, item.Kind, item.Source, draft.Platform,
                draft.MediaId, draft.DiscNumber, draft.DiscCount, draft.SourceBytes,
                draft.Display?.Publisher, draft.Display?.Description, draft.Region, draft.Rating)
            {
                Icon = draft.Icon,
                AvailableContent = FindAvailableContent(draft.TitleId, contentPackages),
                Version = draft.Version,
                DiscMediaIds = draft.DiscMediaIds ?? [],
                ContentIdentity = draft.ContentIdentity
            };
        }
    }

    private static Draft? FromIso(LibraryGame game) => new(game.Title, game.TitleId,
        Platform: game.IsOriginalXbox ? "Original Xbox" : "Xbox 360",
        MediaId: NullIfNoMedia(game.MediaId),
        DiscNumber: game.DiscNumber, DiscCount: game.DiscCount, SourceBytes: game.SourceBytes,
        Region: FormatRegion(game.OriginalRegion), Rating: FormatRating(game.OriginalRating),
        Version: game.Version, DiscMediaIds: game.DiscMediaIds, ContentIdentity: game.ContentIdentity,
        Icon: game.Icon);

    private static Draft? FromGod(ImportedGod package)
    {
        var location = package.Location;
        return new Draft(package.Display?.Name ?? SourceName(package.Source), location.TitleId,
            Platform: location.IsOriginalXboxGod ? "Original Xbox" : "Xbox 360",
            SourceBytes: package.SourceBytes, ContentIdentity: package.ContentIdentity, Display: package.Display);
    }

    /// <summary>Loose content is listed as a game only when it is one; add-ons attach to their title.</summary>
    private static Draft? FromContent(ImportedContent package)
    {
        var location = package.Location;
        return location.IsGame
            ? new Draft(package.Display?.Name ?? SourceName(package.Source), location.TitleId, Display: package.Display)
            : null;
    }

    private static string SourceName(string source) => Path.GetFileName(source.TrimEnd('/'));

    private static AvailableContent[] FindAvailableContent(string titleId, ILookup<string, ImportedContent> contentPackages) =>
        titleId == WellKnownTitle.Unknown ? [] : contentPackages[titleId]
            .Select(package => new AvailableContent(package.Display?.Name ?? Path.GetFileName(package.PackagePath),
                package.Source, package.PackagePath)).ToArray();

    private static string MakeId(LibraryItem item) =>
        Hashing.ShortHex($"{item.Kind}\0{item.Source}", 24);

    private static string? NullIfNoMedia(string mediaId) => mediaId == NoMedia ? null : mediaId;

    private static string? FormatRegion(uint? region)
    {
        if (region is not > 0)
            return null;
        var names = new List<string>();
        if ((region.Value & 1) != 0) names.Add("NTSC-U");
        if ((region.Value & 2) != 0) names.Add("NTSC-J");
        if ((region.Value & 4) != 0) names.Add("PAL");
        return names.Count > 0 ? string.Join(", ", names) : $"0x{region:X8}";
    }

    private static string? FormatRating(uint? rating) => rating switch
    {
        1 => "AO",
        2 => "M",
        3 => "T",
        4 => "E",
        5 => "K-A",
        6 => "EC",
        _ => null
    };
}
