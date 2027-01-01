using X360NetDrive.Server.Storage;

namespace X360NetDrive.Server.God;

internal static class ContentLayout
{
    /// <summary>
    /// Builds <c>Content/0000000000000000/{title}/{type}</c> and returns the root;
    /// <paramref name="typeDirectory"/> is where the package files belong.
    /// </summary>
    public static VirtualDirectory Create(string titleId, string contentType, DateTimeOffset modified,
        out VirtualDirectory typeDirectory)
    {
        var root = new VirtualDirectory("Content", modified);
        var users = new VirtualDirectory("0000000000000000", modified);
        var title = new VirtualDirectory(titleId, modified);
        typeDirectory = new VirtualDirectory(contentType, modified);
        root.Add(users);
        users.Add(title);
        title.Add(typeDirectory);
        return root;
    }
}
