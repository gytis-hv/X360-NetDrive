using X360NetDrive.Server.God;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>
/// Imports ready-made GOD packages and loose STFS content packages from a directory tree. With a
/// <paramref name="label"/> (one of several library roots) what is found is named <c>label/path</c>.
/// </summary>
internal sealed class GodRootImporter(ScanContext ctx, string cacheDirectory, int maxConcurrency, string? label = null)
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public async Task ImportAsync(string godSource)
    {
        if (!Directory.Exists(godSource))
            throw new DirectoryNotFoundException($"GOD root does not exist: {godSource}");
        if ((File.GetAttributes(godSource) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("GOD root cannot be a symbolic link.");
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        var directories = Directory.EnumerateDirectories(godSource, "*", options)
            .Where(path => Path.GetFileName(path).EndsWith(".data", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal).ToArray();
        foreach (string directory in directories)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            await ImportGodPackageAsync(godSource, directory);
        }

        var dataDirectories = directories.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // An image that was just indexed is an ISO, not a content package: opening it again would cost a read at
        // the start of every image, which on a spinning disk is a seek into each multi-gigabyte file.
        var indexedIsos = ctx.Identities.Select(identity => identity.SourcePath).ToHashSet(PathComparer);
        var paths = Directory.EnumerateFiles(godSource, "*", options)
            .Order(StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal).ToArray();
        var cache = await LooseContentCache.LoadAsync(cacheDirectory, godSource, ctx.Logger, ctx.CancellationToken);
        cache.Retain(paths);
        var loosePaths = paths
            .Where(path =>
            {
                string relative = LibraryScanner.RelativePath(godSource, path);
                return !relative.Split('/').SkipLast(1).Any(part => part.EndsWith(".data", StringComparison.OrdinalIgnoreCase)) &&
                    !dataDirectories.Contains(path + ".data") && !indexedIsos.Contains(path);
            });
        foreach (string[] batch in loosePaths.Chunk(maxConcurrency))
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            var probes = batch.Select(path => ProbeLooseContentAsync(path,
                RootLabels.Name(label, LibraryScanner.RelativePath(godSource, path)), cache)).ToArray();
            try
            {
                foreach (var probe in await Task.WhenAll(probes))
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    await ImportLooseContentAsync(probe, cache);
                }
            }
            finally
            {
                foreach (var probe in probes)
                    if (probe.IsCompletedSuccessfully)
                        probe.Result.Dispose();
            }
        }
        await cache.SaveAsync(ctx.CancellationToken);
        ctx.CacheFiles.Add(cache.Path);
    }

    private async Task ImportGodPackageAsync(string godSource, string directory)
    {
        string relative = RootLabels.Name(label, LibraryScanner.RelativePath(godSource, directory));
        ExistingGodPackage? package = null;
        try
        {
            package = await ExistingGodPackage.OpenAsync(directory, ctx.CancellationToken);
            ContentTree.ValidateFits(package.ContentRoot);
            var display = await PackageDisplayMetadata.ReadAsync(package.Files[0], ctx.CancellationToken);
            package.Files[0].Release();
            ctx.GodItems.Add(new GodItem(new ImportedGod(relative, $"Content/{package.PackageRelativePath}")
            {
                Display = display,
                ContentIdentity = package.ContentIdentity,
                SourceBytes = package.Files.Sum(part => part.Length)
            }, ContentTree.WrapRoot(package.ContentRoot)));
            foreach (var file in package.Files)
            {
                ctx.GodIdentities.Add(new LibraryIdentity(file.SourcePath, file.Length, file.LastModified.UtcTicks,
                    $"Content/{package.PackageRelativePath}/{file.Name}"));
                ctx.Touch(file.LastModified);
            }
            ctx.Resources.Add(package);
            package = null;
        }
        catch (Exception error) when (ContentTree.IsSkippable(error))
        {
            ctx.Exclude("GOD package", relative, error.Message);
        }
        finally
        {
            package?.Dispose();
        }
    }

    private async Task<LooseProbe> ProbeLooseContentAsync(string path, string relative, LooseContentCache cache)
    {
        LocalVirtualFile? candidate = null;
        try
        {
            candidate = new LocalVirtualFile(path);
            bool cached = cache.TryGet(candidate, out var header, out var display);
            if (!cached)
                header = await StfsHeader.TryReadAsync(candidate, ctx.CancellationToken);
            var probe = new LooseProbe(relative, candidate, header, display, cached, null);
            candidate = null;
            return probe;
        }
        catch (Exception error) when (ContentTree.IsSkippable(error))
        {
            return new LooseProbe(relative, null, null, null, false, error.Message);
        }
        finally
        {
            candidate?.Dispose();
        }
    }

    private async Task ImportLooseContentAsync(LooseProbe probe, LooseContentCache cache)
    {
        string relative = probe.Relative;
        if (probe.Error is not null)
        {
            ReportLooseError(relative, probe.Error);
            return;
        }
        if (probe.File is not { } candidate)
            return;
        if (probe.Header is not { } header)
        {
            if (!probe.Cached)
                cache.Remember(candidate, null, null);
            return;
        }
        try
        {
            if (header.Type is GodMetadata.OriginalXboxContentType or GodMetadata.GamesOnDemandContentType)
            {
                ctx.Exclude("GOD package", relative, "GOD header has no matching .data directory.");
                return;
            }
            uint titleId = header.ValidateFor(candidate);
            var display = probe.Cached ? probe.Display : await PackageDisplayMetadata.ReadAsync(candidate, ctx.CancellationToken);
            if (!probe.Cached)
                cache.Remember(candidate, header, display);
            string packagePath = ctx.Content.Add(candidate, titleId, header.Type);
            ctx.ContentItems.Add(new ContentItem(new ImportedContent(relative, $"Content/{packagePath}") { Display = display }));
            ctx.GodIdentities.Add(new LibraryIdentity(candidate.SourcePath, candidate.Length,
                candidate.LastModified.UtcTicks, $"Content/{packagePath}"));
            ctx.Touch(candidate.LastModified);
            candidate.Release();
            ctx.Resources.Add(candidate);
            probe.Transfer();
        }
        catch (Exception error) when (ContentTree.IsSkippable(error))
        {
            ReportLooseError(relative, error.Message);
        }
    }

    private void ReportLooseError(string relative, string reason)
    {
        ctx.Logger.LogWarning("Unable to inspect GOD source {Source}: {Reason}", relative, reason);
        ctx.Excluded.Add(new ExcludedSource(relative, $"Could not inspect GOD source: {reason}"));
    }

    private sealed class LooseProbe(string relative, LocalVirtualFile? file, StfsHeader? header,
        PackageDisplayMetadata? display, bool cached, string? error) : IDisposable
    {
        public string Relative => relative;
        public LocalVirtualFile? File { get; private set; } = file;
        public StfsHeader? Header => header;
        public PackageDisplayMetadata? Display => display;
        public bool Cached => cached;
        public string? Error => error;

        public void Transfer() => File = null;
        public void Dispose() => File?.Dispose();
    }
}
