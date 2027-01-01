using System.Text.Json;
using X360NetDrive.Server.Pis;

namespace X360NetDrive.Server;

internal sealed class ServerSettings(string piKey, string webKey, IReadOnlyList<PiAddress>? pis = null)
{
    public string PiKey { get; } = piKey;
    public string WebKey { get; } = webKey;
    public IReadOnlyList<PiAddress> Pis { get; } = pis?.ToArray() ?? [];
}

internal static class ServerSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public static async Task<(ServerSettings Settings, bool WebKeyGenerated)> LoadOrCreateAsync(
        string path, CancellationToken cancellationToken = default)
    {
        string fullPath = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException("The settings file needs a parent directory.", nameof(path));
        Directory.CreateDirectory(directory);

        if (File.Exists(fullPath))
        {
            var existing = await ReadAsync(fullPath, cancellationToken);
            if (existing.WebKey is not null)
                return (new ServerSettings(existing.PiKey, existing.WebKey, ParsePis(existing.Pis)), false);

            var updated = new ServerSettings(existing.PiKey, SharedKey.Generate().Value, ParsePis(existing.Pis));
            await WriteAtomicallyAsync(fullPath, updated, overwrite: true, cancellationToken);
            return (updated, true);
        }

        var created = new ServerSettings(SharedKey.Generate().Value, SharedKey.Generate().Value);
        try
        {
            await WriteAtomicallyAsync(fullPath, created, overwrite: false, cancellationToken);
            return (created, true);
        }
        catch (IOException) when (File.Exists(fullPath))
        {
            var existing = await ReadAsync(fullPath, cancellationToken);
            return (new ServerSettings(existing.PiKey, existing.WebKey
                ?? throw new InvalidDataException($"{fullPath}: the web key is missing."), ParsePis(existing.Pis)), false);
        }
    }

    private static async Task<PersistedSettings> ReadAsync(string path, CancellationToken cancellationToken)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"{path}: the server settings file cannot be a symbolic link.");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        PersistedSettings? persisted;
        try
        {
            await using var stream = File.OpenRead(path);
            persisted = await JsonSerializer.DeserializeAsync<PersistedSettings>(stream, JsonOptions, cancellationToken);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"{path}: the server settings file is not valid JSON.", error);
        }

        if (persisted?.PiKey is null)
            throw new InvalidDataException($"{path}: the Pi key is missing from the server settings.");
        try
        {
            _ = SharedKey.Parse(persisted.PiKey);
            if (persisted.WebKey is not null)
                _ = SharedKey.Parse(persisted.WebKey);
            _ = ParsePis(persisted.Pis);
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException($"{path}: {error.Message}", error);
        }

        return persisted;
    }

    private static PiAddress[] ParsePis(string[]? pis) =>
        pis is null ? [] : pis.Select(value => PiAddress.Parse(value
            ?? throw new ArgumentException("A Pi address is missing."))).Distinct().ToArray();

    public static async Task SaveAsync(string path, ServerSettings settings, CancellationToken cancellationToken = default)
    {
        string fullPath = Path.GetFullPath(path);
        _ = await ReadAsync(fullPath, cancellationToken);
        await WriteAtomicallyAsync(fullPath, settings, overwrite: true, cancellationToken);
    }

    private static async Task WriteAtomicallyAsync(string path, ServerSettings settings, bool overwrite,
        CancellationToken cancellationToken)
    {
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            await using (var stream = new FileStream(temporary, options))
                await JsonSerializer.SerializeAsync(stream, new PersistedSettings(settings.PiKey, settings.WebKey,
                    settings.Pis.Select(pi => pi.ToString()).ToArray()),
                    JsonOptions, cancellationToken);
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private sealed record PersistedSettings(string PiKey, string? WebKey, string[]? Pis = null);
}
