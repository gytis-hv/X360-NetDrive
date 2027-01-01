using System.Text.Json.Serialization;
using X360NetDrive.Server.God;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

// Read model: the records served in the manifest and shown on the library page.

public sealed record LibraryGame(string Source, string Title, string TitleId, string MediaId,
    byte DiscNumber, byte DiscCount, string PackagePath)
{
    [JsonIgnore] public byte[]? Icon { get; init; }
    public bool IsOriginalXbox { get; init; }
    public long SourceBytes { get; init; }
    public uint? OriginalRegion { get; init; }
    public uint? OriginalRating { get; init; }
    public uint Version { get; init; }
    public uint[] DiscMediaIds { get; init; } = [];
    public string? ContentIdentity { get; init; }
}

public sealed record ExcludedSource(string Source, string Reason);
public sealed record LibraryWarning(string Source, string Reason);
public sealed record LibraryDuplicate(string Source, string CanonicalSource, string Reason);
public sealed record ImportedGod(string Source, string PackagePath)
{
    [JsonIgnore] public PackageDisplayMetadata? Display { get; init; }
    public string? ContentIdentity { get; init; }
    public long SourceBytes { get; init; }
    internal PackageLocation Location => PackageLocation.Parse(PackagePath);
}
public sealed record ImportedContent(string Source, string PackagePath)
{
    [JsonIgnore] public PackageDisplayMetadata? Display { get; init; }
    internal PackageLocation Location => PackageLocation.Parse(PackagePath);
}
public sealed record AvailableContent(string Name, string Source, string PackagePath);
public sealed record LibraryVolumeInfo(VirtualDirectory Root, LibraryGame[] Games,
    ImportedGod[] GodPackages, ImportedContent[] ContentPackages);
/// <summary>One exposed game as the library page lists it.</summary>
public sealed record CatalogGame(string Id, string Title, string TitleId, string Kind, string Source,
    string Platform, string? MediaId, byte DiscNumber, byte DiscCount, long? SourceBytes,
    string? Publisher, string? Description, string? Region, string? Rating)
{
    [JsonIgnore] public byte[]? Icon { get; init; }
    public bool HasIcon => Icon is not null;
    public IReadOnlyList<AvailableContent> AvailableContent { get; init; } = [];
    public uint Version { get; init; }
    public uint[] DiscMediaIds { get; init; } = [];
    public string? ContentIdentity { get; init; }
}
