using System.Text.Json;
namespace X360NetDrive.Server.Tests;

public sealed class ServerSettingsStoreTests
{
    [Fact]
    public async Task LoadOrCreateAsync_FirstRunPersistsDistinctKeysAndReloadDoesNotGenerateAgain()
    {
        using var temp = new TemporaryDirectory();
        string path = Path.Combine(temp.Path, "cache", "server-settings.json");

        var first = await ServerSettingsStore.LoadOrCreateAsync(path);

        Assert.True(first.WebKeyGenerated);
        Assert.Matches("^[0-9a-f]{64}$", first.Settings.PiKey);
        Assert.Matches("^[0-9a-f]{64}$", first.Settings.WebKey);
        Assert.NotEqual(first.Settings.PiKey, first.Settings.WebKey);
        using (var json = JsonDocument.Parse(await File.ReadAllTextAsync(path)))
        {
            Assert.Equal(first.Settings.PiKey, json.RootElement.GetProperty("piKey").GetString());
            Assert.Equal(first.Settings.WebKey, json.RootElement.GetProperty("webKey").GetString());
        }

        var second = await ServerSettingsStore.LoadOrCreateAsync(path);
        Assert.False(second.WebKeyGenerated);
        Assert.Equal(first.Settings.PiKey, second.Settings.PiKey);
        Assert.Equal(first.Settings.WebKey, second.Settings.WebKey);
    }

    [Fact]
    public async Task SaveAsync_PersistsPiSettingsAndPreservesWebKey()
    {
        using var temp = new TemporaryDirectory();
        string path = Path.Combine(temp.Path, "cache", "server-settings.json");
        var first = await ServerSettingsStore.LoadOrCreateAsync(path);
        var address = new X360NetDrive.Server.Pis.PiAddress("pi.local", 5000);
        await ServerSettingsStore.SaveAsync(path, new ServerSettings(FakePi.Key, first.Settings.WebKey, [address]));

        var reloaded = await ServerSettingsStore.LoadOrCreateAsync(path);
        Assert.False(reloaded.WebKeyGenerated);
        Assert.Equal(FakePi.Key, reloaded.Settings.PiKey);
        Assert.Equal(first.Settings.WebKey, reloaded.Settings.WebKey);
        Assert.Equal([address], reloaded.Settings.Pis);
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("[\"http://invalid\"]")]
    public async Task LoadOrCreateAsync_RejectsInvalidSavedPiAddresses(string addresses)
    {
        using var temp = new TemporaryDirectory();
        string path = Path.Combine(temp.Path, "server-settings.json");
        await File.WriteAllTextAsync(path, $$"""{"piKey":"{{FakePi.Key}}","webKey":"{{FakePi.WebKey}}","pis":{{addresses}}}""");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ServerSettingsStore.LoadOrCreateAsync(path));

        Assert.Contains(path, error.Message);
        Assert.Contains("Pi address", error.Message);
    }

    [Fact]
    public async Task LoadOrCreateAsync_AddsWebKeyToPiOnlySettingsExactlyOnce()
    {
        using var temp = new TemporaryDirectory();
        string path = Path.Combine(temp.Path, "server-settings.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { piKey = FakePi.Key }));

        var upgraded = await ServerSettingsStore.LoadOrCreateAsync(path);
        var reloaded = await ServerSettingsStore.LoadOrCreateAsync(path);

        Assert.True(upgraded.WebKeyGenerated);
        Assert.Equal(FakePi.Key, upgraded.Settings.PiKey);
        Assert.Matches("^[0-9a-f]{64}$", upgraded.Settings.WebKey);
        Assert.False(reloaded.WebKeyGenerated);
        Assert.Equal(upgraded.Settings.WebKey, reloaded.Settings.WebKey);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal(FakePi.Key, json.RootElement.GetProperty("piKey").GetString());
        Assert.Equal(upgraded.Settings.WebKey, json.RootElement.GetProperty("webKey").GetString());
    }

    [UnixFact]
    public async Task LoadOrCreateAsync_UnixPreservesSharedParentModeAndCreatesOwnerOnlyFile()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var temp = new TemporaryDirectory();
        string directory = Path.Combine(temp.Path, "cache");
        Directory.CreateDirectory(directory);
        const UnixFileMode shared = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute | UnixFileMode.StickyBit;
        File.SetUnixFileMode(directory, shared);
        Assert.Equal(shared, File.GetUnixFileMode(directory));
        string path = Path.Combine(directory, "server-settings.json");

        var first = await ServerSettingsStore.LoadOrCreateAsync(path);
        Assert.True(first.WebKeyGenerated);
        Assert.Equal(shared, File.GetUnixFileMode(directory));
        AssertOwnerOnlyFile(path);

        var second = await ServerSettingsStore.LoadOrCreateAsync(path);
        Assert.False(second.WebKeyGenerated);
        Assert.Equal(shared, File.GetUnixFileMode(directory));
        AssertOwnerOnlyFile(path);
        await ServerSettingsStore.SaveAsync(path, new ServerSettings(FakePi.Key, second.Settings.WebKey));
        Assert.Equal(shared, File.GetUnixFileMode(directory));
        AssertOwnerOnlyFile(path);
    }

    [UnixFact]
    public async Task LoadOrCreateAsync_UnixUpgradePreservesParentModeAndReplacesFileOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var temp = new TemporaryDirectory();
        string directory = Path.Combine(temp.Path, "cache");
        Directory.CreateDirectory(directory);
        const UnixFileMode shared = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(directory, shared);
        Assert.Equal(shared, File.GetUnixFileMode(directory));
        string path = Path.Combine(directory, "server-settings.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { piKey = FakePi.Key }));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var upgraded = await ServerSettingsStore.LoadOrCreateAsync(path);

        Assert.True(upgraded.WebKeyGenerated);
        Assert.Equal(FakePi.Key, upgraded.Settings.PiKey);
        Assert.Equal(shared, File.GetUnixFileMode(directory));
        AssertOwnerOnlyFile(path);
    }

    [UnixFact]
    public async Task LoadOrCreateAsync_UnixRestrictsExistingCompleteFileWithoutChangingParentMode()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var temp = new TemporaryDirectory();
        string directory = Path.Combine(temp.Path, "cache");
        Directory.CreateDirectory(directory);
        const UnixFileMode shared = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        const UnixFileMode permissive = UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.SetUnixFileMode(directory, shared);
        string path = Path.Combine(directory, "server-settings.json");
        string json = JsonSerializer.Serialize(new { piKey = FakePi.Key, webKey = FakePi.WebKey });
        await File.WriteAllTextAsync(path, json);
        File.SetUnixFileMode(path, permissive);
        Assert.Equal(shared, File.GetUnixFileMode(directory));
        Assert.Equal(permissive, File.GetUnixFileMode(path));

        var loaded = await ServerSettingsStore.LoadOrCreateAsync(path);

        Assert.False(loaded.WebKeyGenerated);
        Assert.Equal(FakePi.Key, loaded.Settings.PiKey);
        Assert.Equal(FakePi.WebKey, loaded.Settings.WebKey);
        Assert.Equal(json, await File.ReadAllTextAsync(path));
        Assert.Equal(shared, File.GetUnixFileMode(directory));
        AssertOwnerOnlyFile(path);
    }

    [UnixFact]
    public async Task LoadOrCreateAsync_UnixRejectsSymlinkWithoutChangingTargetOrMode()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var temp = new TemporaryDirectory();
        string target = Path.Combine(temp.Path, "target.json");
        string path = Path.Combine(temp.Path, "server-settings.json");
        string json = JsonSerializer.Serialize(new { piKey = FakePi.Key, webKey = FakePi.WebKey });
        await File.WriteAllTextAsync(target, json);
        const UnixFileMode targetMode = UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.SetUnixFileMode(target, targetMode);
        File.CreateSymbolicLink(path, target);
        Assert.Equal(target, new FileInfo(path).LinkTarget);
        Assert.Equal(targetMode, File.GetUnixFileMode(target));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ServerSettingsStore.LoadOrCreateAsync(path));

        Assert.Contains("symbolic link", error.Message);
        Assert.Equal(target, new FileInfo(path).LinkTarget);
        Assert.Equal(json, await File.ReadAllTextAsync(target));
        Assert.Equal(targetMode, File.GetUnixFileMode(target));
    }

    private static void AssertOwnerOnlyFile(string path)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();

        // A restrictive umask may remove owner permissions; no other mode bits are permitted.
        const UnixFileMode allowed = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(path) & ~allowed);
    }
}

internal sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "Unix file permission bits are not available on Windows.";
    }
}
