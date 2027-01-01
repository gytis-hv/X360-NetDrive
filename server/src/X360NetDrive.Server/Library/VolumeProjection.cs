using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>Builds the exported directory tree from the package paths of the chosen library items.</summary>
internal static class VolumeProjection
{
    public static VirtualDirectory Project(VirtualDirectory root, IEnumerable<LibraryItem> items)
    {
        var result = new VirtualDirectory("", root.LastModified);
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
