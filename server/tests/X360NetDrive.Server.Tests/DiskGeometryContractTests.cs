using X360NetDrive.Server.Fat;

namespace X360NetDrive.Server.Tests;

/// <summary>
/// The Pi agent hard-codes these values (sectorBytes and maximumDiskBytes in rpi/agent/link.go) and
/// refuses a drive that does not fit them.
/// </summary>
public sealed class DiskGeometryContractTests
{
    [Fact]
    public void Fat32Disk_GeometryMatchesPiAgentContract()
    {
        Assert.Equal(4096, Fat32Disk.SectorSize);
        Assert.Equal(17592186040320L, Fat32Disk.MaximumDiskBytes);
    }
}
