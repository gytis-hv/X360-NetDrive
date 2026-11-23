using X360NetDrive.Server.Fat;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

internal sealed record LibraryItem(string Source, string Kind, int Index, string[] Paths);
internal sealed record LibrarySelection(VirtualDirectory Root, LibraryItem[] OrderedItems, int IncludedCount);

internal static class LibraryCapacity
{
    public static LibrarySelection Select(VirtualDirectory root, IEnumerable<LibraryItem> items, long maximumBytes)
    {
        var ordered = items.OrderBy(item => item.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Source, StringComparer.Ordinal)
            .ThenBy(item => item.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Index).ToArray();

        VirtualDirectory Project(int count)
        {
            var result = new VirtualDirectory("", root.LastModified);
            if (root.Find("Games") is VirtualDirectory games)
                result.Add(new VirtualDirectory(games.Name, games.LastModified));
            for (var index = 0; index < count; index++)
                foreach (var path in ordered[index].Paths)
                    AddPath(result, root, path);
            return result;
        }

        bool Fits(VirtualDirectory candidate)
        {
            try
            {
                return new Fat32Disk(candidate).Length <= maximumBytes;
            }
            catch (Fat32CapacityException)
            {
                return false;
            }
        }

        if (Fits(root))
            return new LibrarySelection(root, ordered, ordered.Length);

        var low = 0;
        var high = ordered.Length;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (Fits(Project(middle)))
                low = middle;
            else
                high = middle - 1;
        }
        return new LibrarySelection(Project(low), ordered, low);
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
