using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>
/// Exposes the downloadable content found inside indexed ISO images and reports their installer title updates.
/// Reading the images is done earlier, while they are indexed (see <see cref="EmbeddedProbeReader"/>); this is where
/// what was found is put together with the rest of the library, in image order, so the library and its warnings
/// come out the same however the images were read.
/// </summary>
internal sealed class EmbeddedContentScanner(ScanContext ctx)
{
    public void Expose()
    {
        foreach (var (isoSource, partition, probe) in ctx.EmbeddedProbes)
        {
            foreach (var finding in probe.Findings)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                string relative = $"{isoSource}!/{finding.Path}";
                if (finding.Warning is { } warning)
                {
                    ctx.ReportWarning(relative, warning);
                    continue;
                }
                try
                {
                    var package = new SliceVirtualFile(finding.Name, partition, finding.Start, finding.Length);
                    string packagePath = ctx.Content.Add(package, finding.TitleId, finding.Type);
                    ctx.ContentItems.Add(new ContentItem(new ImportedContent(relative, $"Content/{packagePath}") { Display = finding.Display }));
                }
                catch (Exception error) when (ContentTree.IsSkippable(error))
                {
                    ctx.ReportWarning(relative, $"Unable to expose ISO content: {error.Message}");
                }
            }
        }
    }
}
