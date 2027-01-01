using X360NetDrive.Server.Fat;
using X360NetDrive.Server.God;
using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.Library;

/// <summary>Accumulates validated loose content packages into one virtual <c>Content</c> tree.</summary>
internal sealed class ContentTree
{
    public VirtualDirectory? Root { get; private set; }

    public static bool IsSkippable(Exception error) =>
        error is InvalidDataException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException;

    /// <returns>The package path relative to <c>Content/</c>.</returns>
    public string Add(VirtualFile package, uint titleId, uint type)
    {
        string packagePath = $"0000000000000000/{titleId:X8}/{type:X8}/{package.Name}";
        if (Root?.Find(packagePath) is not null)
            throw new InvalidDataException($"Duplicate content package path: Content/{packagePath}");
        var packageRoot = CreateRoot(package, titleId, type);
        ValidateFits(packageRoot);
        if (Root is null)
            Root = packageRoot;
        else
            Merge(Root, packageRoot);
        return packagePath;
    }

    /// <summary>Rejects a candidate that can never fit FAT32; whole-library capacity is checked separately.</summary>
    public static void ValidateFits(VirtualDirectory candidate)
    {
        try
        {
            Fat32Disk.Validate(candidate);
        }
        catch (Fat32CapacityException)
        {
            // Capacity is handled for the ordered library as a whole.
        }
    }

    public static VirtualDirectory WrapRoot(VirtualDirectory content)
    {
        var root = new VirtualDirectory("", content.LastModified);
        root.Add(content);
        return root;
    }

    private static VirtualDirectory CreateRoot(VirtualFile package, uint titleId, uint type)
    {
        var root = ContentLayout.Create($"{titleId:X8}", $"{type:X8}", package.LastModified, out var typeDirectory);
        typeDirectory.Add(package);
        return root;
    }

    private static void Merge(VirtualDirectory destination, VirtualDirectory source)
    {
        foreach (var child in source.Children)
        {
            if (child is VirtualDirectory directory && destination.Find(child.Name) is VirtualDirectory existing)
                Merge(existing, directory);
            else
                destination.Add(child);
        }
    }
}
