using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>The kinds of library sources.</summary>
internal static class ItemKind
{
    public const string Iso = "iso";
    public const string God = "god";
    public const string Content = "content";
}

/// <summary>Content-type identifiers: directory names under a title, and STFS header values.</summary>
internal static class ContentTypes
{
    public const string XboxOriginalGod = "00005000";
    public const string Arcade = "000D0000";
    public const string XboxLiveArcade = "00004000";
    public const uint DownloadableContent = 2;
    public const uint TitleUpdate = 0x000b0000;
}

/// <summary>Well-known title IDs.</summary>
internal static class WellKnownTitle
{
    /// <summary>Content that declares no owning title (also used for original Xbox without a usable ID).</summary>
    public const string Unknown = "00000000";

    /// <summary>The shared title ID carried by installer discs.</summary>
    public const string Installer = "FFED2000";
}

/// <summary>
/// Where an exported package sits in the Xbox content tree:
/// <c>Content/0000000000000000/{TitleId}/{ContentType}/{Name}</c>.
/// </summary>
internal readonly record struct PackageLocation(string TitleId, string ContentType, string Name)
{
    /// <summary>Launchable content (arcade titles) as opposed to add-ons attached to a title.</summary>
    public bool IsGame => ContentType is ContentTypes.Arcade or ContentTypes.XboxLiveArcade;
    public bool IsOriginalXboxGod => ContentType == ContentTypes.XboxOriginalGod;

    public static PackageLocation Parse(string packagePath)
    {
        var parts = packagePath.Split('/');
        if (parts.Length != 5 || parts[0] != "Content")
            throw new InvalidDataException($"Unexpected package path: {packagePath}");
        return new PackageLocation(parts[2], parts[3], parts[4]);
    }
}

/// <summary>
/// One source the library exposes. Each item knows the package paths it contributes to the exported
/// volume and, for ISO/GOD sources, the tree those paths are resolved against.
/// </summary>
internal abstract record LibraryItem(string Source, string Kind, string[] Paths, VirtualDirectory? ExportRoot = null)
{
    public (string Kind, string Source) Key => (Kind, Source);
}

internal sealed record IsoItem(LibraryGame Game, VirtualDirectory Export)
    : LibraryItem(Game.Source, ItemKind.Iso, [Game.PackagePath, Game.PackagePath + ".data"], Export);

internal sealed record GodItem(ImportedGod Package, VirtualDirectory Export)
    : LibraryItem(Package.Source, ItemKind.God, [Package.PackagePath, Package.PackagePath + ".data"], Export);

internal sealed record ContentItem(ImportedContent Package)
    : LibraryItem(Package.Source, ItemKind.Content, [Package.PackagePath]);
