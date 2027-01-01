using X360NetDrive.Server.Pis;

namespace X360NetDrive.Server;

internal sealed class PiConfiguration(string path, ServerSettings initial, PiLinkService links)
{
    private readonly SemaphoreSlim updateGate = new(1, 1);
    private ServerSettings current = initial;

    public SharedKey PiKey => SharedKey.Parse(Volatile.Read(ref current).PiKey);

    public async Task UpdateAsync(string? newKey, IReadOnlyList<PiAddress> addresses, CancellationToken cancellationToken)
    {
        await updateGate.WaitAsync(cancellationToken);
        try
        {
            var previous = Volatile.Read(ref current);
            var key = SharedKey.Parse(newKey ?? previous.PiKey);
            if (key.Value == previous.WebKey)
                throw new ArgumentException("The Pi key must be different from the web UI password.");
            var updated = new ServerSettings(key.Value, previous.WebKey, addresses);
            await ServerSettingsStore.SaveAsync(path, updated, cancellationToken);
            Volatile.Write(ref current, updated);
            links.Reconfigure(key, updated.Pis);
        }
        finally
        {
            updateGate.Release();
        }
    }
}
