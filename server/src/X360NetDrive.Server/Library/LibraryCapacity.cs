using X360NetDrive.Server.Fat;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

internal sealed record LibraryItem(string Source, string Kind, int Index, string[] Paths,
    VirtualDirectory? ExportRoot = null);
internal sealed record LibraryVolume(VirtualDirectory Root, LibraryItem[] Items);

internal static class LibraryCapacity
{
    private const long VolumeSizeStep = 64L * 1024 * 1024;

    public static LibraryVolume[] Split(VirtualDirectory root, IEnumerable<LibraryItem> items, long maximumBytes,
        int maximumVolumes = 7, int sectorBytes = Fat32Disk.SectorSize)
    {
        var ordered = items.OrderBy(item => item.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Source, StringComparer.Ordinal)
            .ThenBy(item => item.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Index).ToArray();

        bool Fits(VirtualDirectory candidate, long limit)
        {
            try
            {
                return new Fat32Disk(candidate, sectorBytes: sectorBytes).Length <= limit;
            }
            catch (Fat32CapacityException)
            {
                return false;
            }
        }

        if (Fits(root, maximumBytes))
            return [new LibraryVolume(root, ordered)];

        var volumes = new List<LibraryVolume>();
        var start = 0;
        while (start < ordered.Length)
        {
            if (volumes.Count == maximumVolumes)
                throw new InvalidDataException($"The library exceeds the maximum of {maximumVolumes} USB volumes.");
            var volumeLimit = maximumBytes - volumes.Count * VolumeSizeStep;
            var low = 0;
            var high = ordered.Length - start;
            while (low < high)
            {
                var middle = low + (high - low + 1) / 2;
                if (Fits(Project(root, ordered.Skip(start).Take(middle)), volumeLimit))
                    low = middle;
                else
                    high = middle - 1;
            }
            if (low == 0)
                throw new InvalidDataException($"Library item exceeds USB volume {volumes.Count + 1}'s {sectorBytes}-byte-sector disk capacity: {ordered[start].Source}");
            volumes.Add(new LibraryVolume(Project(root, ordered.Skip(start).Take(low)), ordered[start..(start + low)]));
            start += low;
        }
        return volumes.ToArray();
    }

    public static VirtualDirectory Project(VirtualDirectory root, IEnumerable<LibraryItem> items)
    {
        var result = new VirtualDirectory("", root.LastModified);
        if (root.Find("Games") is VirtualDirectory games)
            result.Add(new VirtualDirectory(games.Name, games.LastModified));
        foreach (var item in items)
            foreach (var path in item.Paths)
                AddPath(result, item.ExportRoot ?? root, path);
        return result;
    }

    private static void AddPath(VirtualDirectory destination, VirtualDirectory source, string path)
    {
        var segments = path.Split('/');
        var sourceParent = source;
        var destinationParent = destination;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            sourceParent = sourceParent.Find(segments[index]) as VirtualDirectory
                ?? throw new InvalidDataException($"Missing library directory: {path}");
            if (destinationParent.Find(segments[index]) is not VirtualDirectory next)
            {
                next = new VirtualDirectory(sourceParent.Name, sourceParent.LastModified);
                destinationParent.Add(next);
            }
            destinationParent = next;
        }
        var node = sourceParent.Find(segments[^1])
            ?? throw new InvalidDataException($"Missing library item: {path}");
        destinationParent.Add(node);
    }
}
