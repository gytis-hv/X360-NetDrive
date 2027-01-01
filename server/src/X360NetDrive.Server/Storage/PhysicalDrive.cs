using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace X360NetDrive.Server.Storage;

/// <summary>
/// Tells which physical disk a file is on. Reads of one disk should take turns (a spinning disk serving two
/// sequential readers seeks between them and goes slower than either alone), while reads of different disks
/// can go on together. Two volumes on one disk share a key, and so do files reached through a folder that another
/// disk is mounted on, where the system says so. Where it does not (a network share, a volume that spans disks, a
/// platform with no way to ask) the key names the volume or share. That can only be wrong by being too coarse (virtual
/// disks that report one device number share a key and take turns) or, for the same disk reached by two names (a
/// <c>subst</c> drive), too fine: nothing here makes a scan that has one library root worse than a single gate.
/// </summary>
internal static partial class PhysicalDrive
{
    private static readonly ConcurrentDictionary<string, string> Known =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>A key that is the same for files on the same disk. Never throws: it only serves to let scans overlap.</summary>
    public static string KeyOf(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows())
                return Known.GetOrAdd(Path.GetPathRoot(full) ?? "", WindowsKey);
            if (OperatingSystem.IsLinux())
                return Known.GetOrAdd(Path.GetDirectoryName(full) ?? "/", directory => LinuxKey(directory));
            return "root:" + (Path.GetPathRoot(full) ?? "");
        }
        catch (Exception)
        {
            // Not being able to tell is not worth failing a scan for: treat it as one disk with everything else.
            return "unknown";
        }
    }

    // ---- Windows: the device number of the disk that holds a drive letter's volume.

    private const uint IoctlStorageGetDeviceNumber = 0x002D1080;
    private const uint ShareReadWrite = 3;
    private const uint OpenExisting = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct StorageDeviceNumber
    {
        public uint DeviceType;
        public uint DeviceNumber;
        public uint PartitionNumber;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, uint inputSize,
        out StorageDeviceNumber output, uint outputSize, out uint returned, IntPtr overlapped);

    private static string WindowsKey(string root)
    {
        if (root.Length == 3 && root[1] == ':' && char.IsAsciiLetter(root[0]))
        {
            // Opened with no access at all: asking which disk a volume is on needs no rights.
            using var volume = CreateFile($@"\\.\{root[0]}:", 0, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (!volume.IsInvalid && DeviceIoControl(volume, IoctlStorageGetDeviceNumber, IntPtr.Zero, 0, out var number,
                    (uint)Marshal.SizeOf<StorageDeviceNumber>(), out _, IntPtr.Zero))
                return $"disk:{number.DeviceType}:{number.DeviceNumber}";
        }
        // A share, a path form this does not take apart, or a volume that is not on one disk: the root is the answer.
        return "root:" + root;
    }

    // ---- Linux: the mount the path is under, and the block device behind it, up to the whole disk.

    private static string LinuxKey(string directory) =>
        KeyFromMountInfo(directory, File.ReadLines("/proc/self/mountinfo"), SysfsDisk);

    /// <summary>
    /// <paramref name="mountInfo"/> is the lines of <c>/proc/self/mountinfo</c> and <paramref name="diskOf"/> maps a
    /// <c>major:minor</c> to the whole disk behind it (or null if it has none); both are passed in so that tests need no Linux.
    /// </summary>
    internal static string KeyFromMountInfo(string path, IEnumerable<string> mountInfo, Func<string, string?> diskOf)
    {
        (string Point, string Device)? best = null;
        foreach (string line in mountInfo)
        {
            // "36 35 98:0 /mnt1 /mnt/dir rw,noatime master:1 - ext3 /dev/root rw": id, parent, major:minor, root, mount point.
            var fields = line.Split(' ');
            if (fields.Length < 5)
                continue;
            string point = Unescape(fields[4]);
            // On a tie the later line is what is visible: something mounted over the earlier one.
            if (IsUnder(path, point) && (best is null || point.Length >= best.Value.Point.Length))
                best = (point, fields[2]);
        }
        if (best is not { } mount)
            return "root:/";
        return diskOf(mount.Device) is { } disk ? "disk:" + disk : $"mount:{mount.Point}:{mount.Device}";
    }

    private static bool IsUnder(string path, string mountPoint) =>
        mountPoint == "/" || path == mountPoint || path.StartsWith(mountPoint + "/", StringComparison.Ordinal);

    /// <summary>mountinfo writes a space, tab, newline or backslash in a path as a backslash and three octal digits.</summary>
    private static string Unescape(string field) =>
        OctalEscape().Replace(field, match => ((char)Convert.ToInt32(match.Groups[1].Value, 8)).ToString());

    [GeneratedRegex(@"\\([0-7]{3})")]
    private static partial Regex OctalEscape();

    private static string? SysfsDisk(string majorMinor)
    {
        // Major 0 is no block device at all: a network file system, tmpfs, an overlay.
        if (majorMinor.StartsWith("0:", StringComparison.Ordinal))
            return null;
        var target = Directory.ResolveLinkTarget($"/sys/dev/block/{majorMinor}", returnFinalTarget: true);
        if (target is null)
            return null;
        // A partition's directory sits inside its disk's, and says so.
        return File.Exists(Path.Combine(target.FullName, "partition")) ? Path.GetDirectoryName(target.FullName) : target.FullName;
    }
}
