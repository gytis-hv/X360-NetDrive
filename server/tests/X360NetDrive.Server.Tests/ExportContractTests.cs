using System.Text.Json;
using X360NetDrive.Server.Http;

namespace X360NetDrive.Server.Tests;

/// <summary>Pins the JSON property names of the endpoints that describe the library.</summary>
public sealed class ExportContractTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void ManifestResponse_KeepsWireProperties()
    {
        var manifest = new ManifestResponse("0123456789abcdef01234567", 4096, 4096, [], [], [], [], [], []);

        Assert.Equal(
            ["snapshot", "diskBytes", "sectorBytes", "games", "godPackages", "contentPackages",
                "excluded", "warnings", "duplicates"],
            Keys(manifest));
    }

    [Fact]
    public void HealthResponse_KeepsWireProperties() =>
        Assert.Equal(
            ["status", "games", "godPackages", "contentPackages", "excluded", "warnings", "isosIndexed", "isosTotal",
                "bytesIndexed", "bytesTotal", "hashMegabytesPerSecond", "etaSeconds"],
            Keys(new HealthResponse("ready", 0, 0, 0, 0, 0, 0, 0)));

    private static string[] Keys<T>(T value)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(value, Web));
        return json.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
    }
}
