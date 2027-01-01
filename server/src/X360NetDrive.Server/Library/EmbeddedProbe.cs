using System.Text.Json.Serialization;
using X360NetDrive.Server.God;
using X360NetDrive.Server.Iso;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>
/// One thing found in an ISO's root files or <c>Content</c> folder: a warning to report, or a downloadable-content
/// package to expose. <see cref="Path"/> is where it lies inside the image, such as <c>title_update.bin</c> or
/// <c>Content/0000000000000000/4D5307E6/00000002/name</c>; the library shows it as <c>image.iso!/path</c>. A package
/// is kept as the place it occupies in the image, so it can be exposed without reading the image's directories again.
/// </summary>
internal sealed record EmbeddedFinding(string Path, string? Warning = null, long Start = 0, long Length = 0,
    uint TitleId = 0, uint Type = 0, PackageDisplayMetadata? Display = null)
{
    /// <summary>The package's file name: the last part of <see cref="Path"/>.</summary>
    [JsonIgnore]
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
}

/// <summary>
/// What a scan makes of an ISO's embedded content, in the order it reports it. It depends on the image alone,
/// never on the rest of the library, so it is worked out while the image is indexed and saved with its metadata.
/// Whether a package fits next to the others, or its path is already taken, is decided when the findings are
/// applied (see <see cref="EmbeddedContentScanner"/>).
/// </summary>
internal sealed record EmbeddedProbe(EmbeddedFinding[] Findings)
{
    public static EmbeddedProbe None { get; } = new([]);
}

/// <summary>Reads an image's tree for installer title updates and downloadable content, as a scan reports them.</summary>
internal static class EmbeddedProbeReader
{
    /// <summary>
    /// Whether an ISO's root holds anything the probe looks at. An image without any can be described from saved
    /// metadata alone, without reading its directory tree.
    /// </summary>
    public static bool HasCandidates(VirtualDirectory isoTree) =>
        isoTree.Find("Content") is VirtualDirectory || isoTree.Find("ExpansionInstaller.ini") is not null ||
        isoTree.Children.Any(IsTitleUpdate);

    private static bool IsTitleUpdate(VirtualNode node) =>
        node.Name.StartsWith("title_update", StringComparison.OrdinalIgnoreCase) &&
        node.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A read that failed on the disk rather than on what it held says nothing lasting about the image, so what
    /// it left in the probe must not be saved: <see cref="ProbeResult.Saveable"/> is then false.
    /// </summary>
    public static async Task<ProbeResult> ReadAsync(VirtualDirectory isoTree, CancellationToken cancellationToken)
    {
        var findings = new List<EmbeddedFinding>();
        bool saveable = true;
        void Fail(Exception error) => saveable &= error is not (IOException or UnauthorizedAccessException);

        var updates = isoTree.Children.Where(IsTitleUpdate).ToArray();
        foreach (var node in updates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (node is not VirtualFile update || update.Length < StfsHeader.Size)
                    throw new InvalidDataException("Title update is not a complete STFS package.");
                if (await StfsHeader.TryReadAsync(update, cancellationToken) is not { Type: ContentTypes.TitleUpdate } header)
                    throw new InvalidDataException("Title update has an invalid signature or content type.");
                uint titleId = header.ValidateFor(update);
                findings.Add(new EmbeddedFinding(node.Name, $"Installer title update is not exposed: title {titleId:X8}, " +
                    $"media {header.MediaId:X8}, base version {header.BaseVersion:X8}. Compatibility and USB recognition are unverified."));
            }
            catch (Exception error) when (ContentTree.IsSkippable(error))
            {
                Fail(error);
                findings.Add(new EmbeddedFinding(node.Name, $"Unable to inspect installer title update; it is not exposed: {error.Message}"));
            }
        }
        if (updates.Length == 0 && isoTree.Find("ExpansionInstaller.ini") is not null)
            findings.Add(new EmbeddedFinding("ExpansionInstaller.ini", "Installer configuration is not processed; the disc is still exposed."));

        if (isoTree.Find("Content") is VirtualDirectory content)
            await ReadContentAsync(content, findings, Fail, cancellationToken);
        return new ProbeResult(new EmbeddedProbe([.. findings]), saveable);
    }

    private static async Task ReadContentAsync(VirtualDirectory content, List<EmbeddedFinding> findings,
        Action<Exception> fail, CancellationToken cancellationToken)
    {
        var pending = new Stack<(VirtualDirectory Directory, string Path)>();
        pending.Push((content, "Content"));
        while (pending.TryPop(out var entry))
        {
            foreach (var node in entry.Directory.Children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = $"{entry.Path}/{node.Name}";
                if (node is VirtualDirectory directory)
                {
                    pending.Push((directory, path));
                    continue;
                }
                if (node is not SliceVirtualFile candidate)
                    continue;
                try
                {
                    if (await StfsHeader.TryReadAsync(candidate, cancellationToken) is not { Type: ContentTypes.DownloadableContent } header)
                        continue;
                    uint titleId = header.ValidateFor(candidate);
                    var display = await PackageDisplayMetadata.ReadAsync(candidate, cancellationToken);
                    findings.Add(new EmbeddedFinding(path, null, candidate.Start, candidate.Length, titleId, header.Type, display));
                }
                catch (Exception error) when (ContentTree.IsSkippable(error))
                {
                    fail(error);
                    findings.Add(new EmbeddedFinding(path, $"Unable to expose ISO content: {error.Message}"));
                }
            }
        }
    }
}

/// <summary>What <see cref="EmbeddedProbeReader.ReadAsync"/> found, and whether it is fit to be kept for the next scan.</summary>
internal readonly record struct ProbeResult(EmbeddedProbe Probe, bool Saveable);
