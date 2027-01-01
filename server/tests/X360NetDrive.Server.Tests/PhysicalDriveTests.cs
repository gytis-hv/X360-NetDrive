using X360NetDrive.Server.Library;
using X360NetDrive.Server.Storage;
using static X360NetDrive.Server.Tests.LibraryFixtures;

namespace X360NetDrive.Server.Tests;

/// <summary>Telling which physical disk a file is on, so that hashing can overlap across disks and not within one.</summary>
public sealed class PhysicalDriveTests
{
    private static readonly string[] MountInfo =
    [
        "22 1 8:2 / / rw,relatime shared:1 - ext4 /dev/sda2 rw",
        "30 22 8:17 / /mnt/usb1 rw,relatime shared:5 - exfat /dev/sdb1 rw",
        "31 22 8:18 / /mnt/usb1-second rw,relatime shared:6 - exfat /dev/sdb2 rw",
        "32 22 8:33 / /mnt/usb2 rw,relatime shared:7 - ntfs3 /dev/sdc1 rw",
        "33 22 8:49 / /mnt/My\\040Games rw,relatime shared:8 - ext4 /dev/sdd1 rw",
        "34 22 0:51 / /mnt/nas rw,relatime shared:9 - nfs4 nas:/games rw",
        "35 30 8:33 /Xbox /mnt/usb1/linked rw,relatime shared:10 - ntfs3 /dev/sdc1 rw"
    ];

    /// <summary>A sysfs in which partitions 8:17 and 8:18 are on one disk, 8:2 on the system disk, and the rest on their own.</summary>
    private static string? Disk(string majorMinor) => majorMinor switch
    {
        "8:2" => "sda",
        "8:17" or "8:18" => "sdb",
        "8:33" => "sdc",
        "8:49" => "sdd",
        _ => null
    };

    private static string Key(string path) => PhysicalDrive.KeyFromMountInfo(path, MountInfo, Disk);

    [Fact]
    public void KeyFromMountInfo_NamesTheDiskUnderTheMountTheFileIsIn()
    {
        Assert.Equal("disk:sda", Key("/home/me/games"));
        Assert.Equal("disk:sdb", Key("/mnt/usb1/games"));
        Assert.Equal("disk:sdc", Key("/mnt/usb2/Halo 3"));
        Assert.Equal("disk:sdb", Key("/mnt/usb1"));
    }

    [Fact]
    public void KeyFromMountInfo_TwoPartitionsOfADiskShareAKey()
    {
        // Reading either partition moves the same heads.
        Assert.Equal(Key("/mnt/usb1/a"), Key("/mnt/usb1-second/b"));
        Assert.NotEqual(Key("/mnt/usb1/a"), Key("/mnt/usb2/b"));
    }

    [Fact]
    public void KeyFromMountInfo_AMountIsOnlyItsOwnFolderNotAPrefixOfItsName()
    {
        // /mnt/usb1-second is not under /mnt/usb1, though its name begins with it.
        Assert.Equal("disk:sdb", Key("/mnt/usb1-second/x"));
        Assert.Equal("disk:sda", Key("/mnt/usb10/x"));
    }

    [Fact]
    public void KeyFromMountInfo_TheDeepestMountWins_AndALaterOneOverAnEarlierOneOfTheSamePath()
    {
        // Folder /mnt/usb1/linked is another disk's folder mounted inside the first disk's.
        Assert.Equal("disk:sdc", Key("/mnt/usb1/linked/Games"));
        Assert.Equal("disk:sdb", Key("/mnt/usb1/other"));
        string[] stacked =
        [
            "1 0 8:2 / /data rw - ext4 /dev/sda2 rw",
            "2 1 8:17 / /data rw - ext4 /dev/sdb1 rw"
        ];
        Assert.Equal("disk:sdb", PhysicalDrive.KeyFromMountInfo("/data/x", stacked, Disk));
    }

    [Fact]
    public void KeyFromMountInfo_ReadsEscapedMountPoints()
    {
        Assert.Equal("disk:sdd", Key("/mnt/My Games/Halo"));
        Assert.NotEqual("disk:sdd", Key("/mnt/My/Games"));
    }

    [Fact]
    public void KeyFromMountInfo_AMountWithNoDiskBehindItIsKeyedByTheMount()
    {
        // A network share or tmpfs has no block device: it is one unit, not "unknown" and not the system disk.
        string share = Key("/mnt/nas/Xbox");
        Assert.Equal("mount:/mnt/nas:0:51", share);
        Assert.NotEqual(Key("/home"), share);
    }

    [Fact]
    public void KeyFromMountInfo_WithNoMountTableThereIsOneRoot()
    {
        Assert.Equal("root:/", PhysicalDrive.KeyFromMountInfo("/anything", [], Disk));
        Assert.Equal("root:/", PhysicalDrive.KeyFromMountInfo("/anything", ["not a mount line"], Disk));
    }

    [Fact]
    public void KeyOf_IsTheSameForFilesInOneFolderAndNeverThrows()
    {
        using var temp = new TemporaryDirectory();
        string first = Path.Combine(temp.Path, "a.iso");
        string second = Path.Combine(temp.Path, "sub", "b.iso");

        Assert.Equal(PhysicalDrive.KeyOf(first), PhysicalDrive.KeyOf(second));
        Assert.Equal(PhysicalDrive.KeyOf(first), PhysicalDrive.KeyOf(first));
        Assert.False(string.IsNullOrEmpty(PhysicalDrive.KeyOf(first)));
        // Whatever is asked, the answer is some key: a scan is not worth failing over this.
        Assert.False(string.IsNullOrEmpty(PhysicalDrive.KeyOf("")));
        Assert.False(string.IsNullOrEmpty(PhysicalDrive.KeyOf("\0")));
        Assert.False(string.IsNullOrEmpty(PhysicalDrive.KeyOf(Path.Combine(temp.Path, "does", "not", "exist.iso"))));
    }

    [Fact]
    public void KeyOf_OnWindowsNamesTheDiskOfEveryDriveItCanAndOtherwiseTheVolume()
    {
        if (!OperatingSystem.IsWindows())
            return;
        foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.IsReady))
        {
            string key = PhysicalDrive.KeyOf(drive.RootDirectory.FullName);

            Assert.True(key.StartsWith("disk:", StringComparison.Ordinal) || key.StartsWith("root:", StringComparison.Ordinal), key);
            // A file on the drive is on its disk, however deep.
            Assert.Equal(key, PhysicalDrive.KeyOf(Path.Combine(drive.RootDirectory.FullName, "any", "folder", "x.iso")));
            // Drive letters are not case sensitive.
            Assert.Equal(key, PhysicalDrive.KeyOf(drive.RootDirectory.FullName.ToLowerInvariant()));
        }
    }

    [Fact]
    public void HashGates_GiveEachDiskItsOwnGate()
    {
        var gates = new HashGates(2, path => path.StartsWith("/a", StringComparison.Ordinal) ? "A" : "B");

        var first = gates.For("/a/one.iso");

        Assert.Same(first, gates.For("/a/two.iso"));
        Assert.NotSame(first, gates.For("/b/one.iso"));
        Assert.Equal(2, gates.Disks);
        // Each disk may have as many indexes under way as there are hash workers.
        Assert.Equal(2, first.CurrentCount);
        Assert.Equal(2, gates.For("/b/two.iso").CurrentCount);
    }

    [Fact]
    public void HashGates_OnOneDiskImagesTakeTurns()
    {
        var gates = new HashGates(1, _ => "only");

        Assert.True(gates.For("/a").Wait(0));
        Assert.False(gates.For("/b").Wait(0));
        Assert.Equal(1, gates.Disks);
    }
}
