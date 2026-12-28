using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using X360NetDrive.Server.Library;

namespace X360NetDrive.Server.Http;

public sealed class ServerControl
{
    private readonly IsoLibrary library;
    private readonly Uri? pi;
    private readonly Uri server;
    private readonly string token;
    private readonly string statePath;
    private readonly string csrf = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HttpClient client;

    public ServerControl(IsoLibrary library, string? piAddress, string serverAddress, string token, string statePath,
        HttpClient? client = null)
    {
        this.library = library;
        pi = piAddress is null ? null : ParseOrigin(piAddress);
        server = ParseOrigin(serverAddress);
        if (token.Length is < 32 or > 128 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'))
            throw new ArgumentException("Control token must contain 32-128 ASCII letters, digits, underscores or hyphens.");
        this.token = token;
        this.statePath = statePath;
        this.client = client ?? new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false
        }) { Timeout = TimeSpan.FromSeconds(75) };
    }

    private async Task<Uri> ResolvePi(CancellationToken cancellation)
    {
        if (pi is not null)
            return pi;
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var data = Encoding.ASCII.GetBytes(nonce);
        var sent = 0;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
        {
            foreach (var address in adapter.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetwork || address.IPv4Mask is null ||
                    IPAddress.IsLoopback(address.Address))
                    continue;
                var ip = address.Address.GetAddressBytes();
                var mask = address.IPv4Mask.GetAddressBytes();
                var broadcast = new IPAddress(ip.Zip(mask, (a, m) => (byte)(a | ~m)).ToArray());
                await udp.SendAsync(data, new IPEndPoint(broadcast, 49832), cancellation);
                sent++;
            }
        }
        if (sent == 0)
            throw new InvalidOperationException("No IPv4 network is available for Pi discovery; configure --pi-url.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            while (true)
            {
                var reply = await udp.ReceiveAsync(timeout.Token);
                var parts = Encoding.ASCII.GetString(reply.Buffer).Split(':');
                if (parts.Length != 3 || !int.TryParse(parts[0], out var port) || port is < 1 or > 65535 ||
                    parts[1].Length != 32 || parts[1].Any(c => !Uri.IsHexDigit(c)))
                    continue;
                byte[] received;
                try { received = Convert.FromHexString(parts[2]); }
                catch (FormatException) { continue; }
                var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), Encoding.ASCII.GetBytes($"{nonce}:{port}:{parts[1]}"));
                if (CryptographicOperations.FixedTimeEquals(received, expected))
                    found.TryAdd(parts[1], $"http://{reply.RemoteEndPoint.Address}:{port}");
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
        return found.Count switch
        {
            1 => new Uri(found.Single().Value),
            0 => throw new InvalidOperationException("No authenticated Pi found. Check the token and UDP port 49832, or set --pi-url."),
            _ => throw new InvalidOperationException("Multiple authenticated Pis found; select one with --pi-url.")
        };
    }

    private static Uri ParseOrigin(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Control addresses must be HTTP(S) origins without credentials, paths, query strings or fragments.");
        return uri;
    }

    private bool Authorized(HttpRequest request)
    {
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header) ||
            !string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase) || header.Parameter is null)
            return false;
        try
        {
            var value = Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter));
            var expected = Encoding.UTF8.GetBytes("admin:" + token);
            return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(value)), SHA256.HashData(expected));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public async Task Handle(HttpContext context)
    {
        var response = context.Response;
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        response.Headers.CacheControl = "no-store";
        response.Headers.ContentSecurityPolicy = $"default-src 'none'; img-src 'self'; style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        response.Headers.XContentTypeOptions = "nosniff";
        if (!Authorized(context.Request))
        {
            response.Headers.WWWAuthenticate = "Basic realm=\"X360 NetDrive\", charset=\"UTF-8\"";
            response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        string? error = null;
        string? message = null;
        if (HttpMethods.IsPost(context.Request.Method))
        {
            var origin = context.Request.Headers.Origin.ToString();
            if (origin != "" && origin != $"{context.Request.Scheme}://{context.Request.Host}")
            {
                response.StatusCode = StatusCodes.Status403Forbidden;
                await response.WriteAsync("Invalid request origin.");
                return;
            }
            var form = await context.Request.ReadFormAsync();
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(form["csrf"].ToString()), Encoding.UTF8.GetBytes(csrf)) ||
                form["confirm"] != "yes")
            {
                response.StatusCode = StatusCodes.Status400BadRequest;
                error = "Confirm the Xbox is idle and refresh the page before retrying.";
            }
            else if (!await gate.WaitAsync(0))
            {
                response.StatusCode = StatusCodes.Status409Conflict;
                error = "Another mount request is running.";
            }
            else
            {
                var requestSent = false;
                try
                {
                    var games = form["game"].Where(value => !string.IsNullOrEmpty(value)).Select(value => value!).ToArray();
                    var action = form["action"].ToString();
                    if (action is not ("apply" or "mount" or "unmount"))
                        throw new ArgumentException("Unknown control action.");
                    if (action != "unmount")
                        library.ProjectSelection(games);
                    var piAction = action == "unmount" || (action == "apply" && games.Length == 0 && !library.AutoLibrary)
                        ? "unmount" : "mount";
                    var target = await ResolvePi(context.RequestAborted);
                    using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(target, "/agent/" + piAction));
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    request.Content = JsonContent.Create(new { serverUrl = server.ToString(), games, confirm = true });
                    requestSent = true;
                    using var result = await client.SendAsync(request, context.RequestAborted);
                    var body = await result.Content.ReadAsStringAsync(context.RequestAborted);
                    if (!result.IsSuccessStatusCode)
                        throw new InvalidOperationException($"Pi rejected selection change (HTTP {(int)result.StatusCode}): {body}");
                    if (action != "unmount")
                    {
                        message = "The Pi accepted the request, but the server could not save the selection; check the Pi before retrying.";
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(statePath))!);
                        var temp = statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(games), context.RequestAborted);
                            File.Move(temp, statePath, true);
                        }
                        finally
                        {
                            if (File.Exists(temp))
                                File.Delete(temp);
                        }
                    }
                    message = action == "unmount" ? "Unmount requested. The saved game selection is retained." :
                        piAction == "unmount" ? "Selection applied. No games selected; USB disconnected." :
                        library.AutoLibrary ? "Active versions applied. Non-conflicting versions are included automatically; the Xbox may need a library rescan." :
                        "Selection applied. Check the Pi status below; the Xbox may need a library rescan.";
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException or IOException or TaskCanceledException or SocketException)
                {
                    response.StatusCode = ex is ArgumentException && !requestSent
                        ? StatusCodes.Status400BadRequest : StatusCodes.Status502BadGateway;
                    error = message is not null ? $"{message} {ex.Message}" :
                        requestSent && ex is HttpRequestException or TaskCanceledException
                            ? $"The Pi may have received the request; check its status before retrying. {ex.Message}"
                            : ex.Message;
                }
                finally
                {
                    gate.Release();
                }
            }
        }
        else if (!HttpMethods.IsGet(context.Request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        string[] selected = [];
        if (File.Exists(statePath))
        {
            try
            {
                selected = JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(statePath, context.RequestAborted))
                    ?? throw new InvalidDataException("Selection is null.");
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                error = $"Cannot read saved selection: {ex.Message}";
            }
        }
        if (library.AutoLibrary)
        {
            try
            {
                selected = library.ResolveSelection(selected);
            }
            catch (ArgumentException ex)
            {
                error = $"Cannot apply saved active versions: {ex.Message} Choose the versions again before applying.";
                selected = library.ResolveSelection([]);
            }
        }
        string status;
        try
        {
            var target = await ResolvePi(context.RequestAborted);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(target, "/agent/status"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var result = await client.SendAsync(request, context.RequestAborted);
            status = result.IsSuccessStatusCode
                ? await result.Content.ReadAsStringAsync(context.RequestAborted)
                : $"Pi returned HTTP {(int)result.StatusCode}.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or SocketException)
        {
            status = $"Pi unavailable: {ex.Message}";
        }
        static string Escape(string value) => WebUtility.HtmlEncode(value);
        string pageTitle = library.AutoLibrary ? "Active versions" : "Game selection";
        var html = new StringBuilder("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>")
            .Append(pageTitle).Append(" | X360 NetDrive</title><style nonce=\"")
            .Append(nonce).Append("\">").Append(Styles).Append("</style></head><body><main><h1>").Append(pageTitle).Append("</h1>");
        if (error is not null) html.Append("<p role=\"alert\">").Append(Escape(error)).Append("</p>");
        if (message is not null) html.Append("<p role=\"status\">").Append(Escape(message)).Append("</p>");
        var savedConflicts = library.AutoLibrary ? [] : library.GameGroups.Where(group => group.Versions.Count(version =>
            version.Discs.Any(disc => selected.Contains(disc.Id, StringComparer.Ordinal))) > 1).ToArray();
        if (savedConflicts.Length > 0)
            html.Append("<p role=\"alert\">The saved selection contains multiple versions of: ")
                .Append(Escape(string.Join(", ", savedConflicts.Select(group => group.Title))))
                .Append(". Review this game and choose at most one version before mounting.</p>");
        if (library.Catalog.Any(game => game.ContentOnly && selected.Contains(game.Id, StringComparer.Ordinal)))
            html.Append("<p role=\"alert\">The saved selection includes an install disc now exposed as content; review the selection before mounting.</p>");
        var contentWarnings = library.AutoLibrary ? library.Warnings.ToArray() :
            library.Warnings.Where(warning => warning.Reason.StartsWith("Unable to expose ISO content:", StringComparison.Ordinal)).ToArray();
        if (contentWarnings.Length > 0)
        {
            html.Append("<details><summary>").Append(library.AutoLibrary ? "Library warnings (" : "ISO content warnings (")
                .Append(contentWarnings.Length).Append(")</summary><ul>");
            foreach (var warning in contentWarnings)
                html.Append("<li>").Append(Escape(warning.Source)).Append(": ").Append(Escape(warning.Reason)).Append("</li>");
            html.Append("</ul></details>");
        }
        if (library.AutoLibrary && library.Excluded.Count > 0)
        {
            html.Append("<details><summary>Excluded sources (").Append(library.Excluded.Count).Append(")</summary><ul>");
            foreach (var excluded in library.Excluded)
                html.Append("<li>").Append(Escape(excluded.Source)).Append(": ").Append(Escape(excluded.Reason)).Append("</li>");
            html.Append("</ul></details>");
        }
        if (library.AutoLibrary)
        {
            html.Append("<p>Versions with distinct package paths are included automatically, including incomplete or unconfirmed disc sets. Versions with conflicting paths require a choice. The Xbox may merge entries sharing a title ID. Applying changes reconnects USB.</p>");
            if (library.GameGroups.SelectMany(group => group.Versions)
                .Any(version => !library.IsAutomaticallyIncluded(version.Id)))
                html.Append("<p role=\"status\">Some versions have conflicting package paths; choose at most one for each conflicting path.</p>");
        }
        if (library.Duplicates.Count > 0)
        {
            html.Append("<details><summary>Duplicate GOD sources (").Append(library.Duplicates.Count).Append(")</summary><ul>");
            foreach (var duplicate in library.Duplicates)
                html.Append("<li>").Append(Escape(duplicate.Source)).Append(" — using ")
                    .Append(Escape(duplicate.CanonicalSource)).Append(". ").Append(Escape(duplicate.Reason)).Append("</li>");
            html.Append("</ul></details>");
        }
        html.Append("<p>Stop all games and return to the dashboard before switching. Matching add-ons and updates are included by title ID.</p><form method=\"post\" action=\"/control\"><input type=\"hidden\" name=\"csrf\" value=\"").Append(csrf).Append("\"><div class=\"tools\" id=\"tools\" hidden><label for=\"filter\">Search games</label> <input type=\"search\" id=\"filter\" autocomplete=\"off\"> <fieldset><legend>")
            .Append(library.AutoLibrary ? "Configured library" : "Show games (last saved selection)")
            .Append("</legend><label><input type=\"radio\" name=\"mount-filter\" value=\"all\" checked> All</label> <label><input type=\"radio\" name=\"mount-filter\" value=\"mounted\"> ")
            .Append(library.AutoLibrary ? "Active" : "Mounted")
            .Append("</label> <label><input type=\"radio\" name=\"mount-filter\" value=\"unmounted\"> ")
            .Append(library.AutoLibrary ? "With conflicts" : "Not mounted")
            .Append("</label></fieldset> <fieldset><legend>View</legend><label><input type=\"radio\" name=\"view\" value=\"cards\" checked> Cards</label> <label><input type=\"radio\" name=\"view\" value=\"list\"> List</label></fieldset></div><fieldset><legend>Games</legend><div class=\"games\" id=\"games\"");
        if (library.AutoLibrary) html.Append(" data-auto=\"true\"");
        html.Append(">");
        foreach (var group in library.GameGroups)
        {
            var game = group.Versions.SelectMany(version => version.Discs).FirstOrDefault(disc => disc.HasIcon)
                ?? group.Versions[0].Discs[0];
            bool mounted = group.Versions.Any(version => version.Discs.Any(disc => selected.Contains(disc.Id, StringComparer.Ordinal)));
            html.Append("<article class=\"game\" data-mounted=\"").Append(mounted ? "true" : "false").Append('"');
            if (library.AutoLibrary)
                html.Append(" data-conflict=\"").Append(group.Versions.Any(version =>
                    !library.IsAutomaticallyIncluded(version.Id)) ? "true" : "false").Append('"');
            html.Append(">");
            if (game.HasIcon)
                html.Append("<img src=\"/control/icon/").Append(Escape(game.Id)).Append("\" alt=\"\" width=\"64\" height=\"64\" loading=\"lazy\">");
            if (library.AutoLibrary)
            {
                html.Append("<p class=\"title\">").Append(Escape(group.Title)).Append("</p>");
                foreach (var version in group.Versions)
                {
                    if (library.IsAutomaticallyIncluded(version.Id))
                    {
                        html.Append("<p>Automatically included</p>");
                        foreach (var disc in version.Discs)
                            html.Append("<p class=\"source\">").Append(Escape(disc.Source)).Append("</p>");
                    }
                    else
                    {
                        html.Append("<label class=\"choice\" for=\"game-").Append(Escape(version.Id))
                            .Append("\"><input type=\"checkbox\" id=\"game-").Append(Escape(version.Id))
                            .Append("\" name=\"game\" value=\"").Append(Escape(version.Id)).Append('"');
                        if (version.Discs.Any(disc => selected.Contains(disc.Id, StringComparer.Ordinal))) html.Append(" checked");
                        html.Append("><span>Include conflicting version: ")
                            .Append(Escape(string.Join(" + ", version.Discs.Select(disc => $"{disc.Title} — {disc.Source}"))))
                            .Append("</span></label>");
                    }
                    if (version.Ambiguous)
                        html.Append("<p>Disc set could not be matched automatically; only the listed disc is included.</p>");
                    if (version.MissingDiscs > 0)
                        html.Append("<p>Missing discs: ").Append(version.MissingDiscs).Append("</p>");
                }
            }
            else if (group.Versions.Count == 1)
            {
                var version = group.Versions[0];
                if (library.AutoLibrary && !version.Ambiguous && version.MissingDiscs == 0)
                    html.Append("<p class=\"title\">").Append(Escape(group.Title)).Append("</p><p>Automatically included</p>");
                else
                {
                    html.Append("<label class=\"choice\" for=\"game-").Append(Escape(game.Id))
                        .Append("\"><input type=\"checkbox\" id=\"game-").Append(Escape(game.Id))
                        .Append("\" name=\"game\" value=\"").Append(Escape(version.Id)).Append('"');
                    if (version.Discs.Any(disc => selected.Contains(disc.Id, StringComparer.Ordinal))) html.Append(" checked");
                    html.Append("><span class=\"title\">").Append(Escape(group.Title)).Append("</span></label>");
                }
                if (version.Discs.Count > 1)
                    html.Append("<p>").Append(version.Discs.Count).Append(" playable discs included</p>");
                if (version.Ambiguous)
                    html.Append("<p>Disc set could not be matched automatically; this selection contains only the listed disc.</p>");
                if (version.MissingDiscs > 0)
                    html.Append("<p>Missing discs: ").Append(version.MissingDiscs).Append("</p>");
            }
            else
            {
                html.Append("<label class=\"title\" for=\"game-").Append(Escape(game.Id)).Append("\">")
                    .Append(Escape(group.Title)).Append("</label><select id=\"game-").Append(Escape(game.Id))
                    .Append("\" name=\"game\"><option value=\"\">")
                    .Append(library.AutoLibrary ? "Choose an active version (not exposed)" : "Not selected").Append("</option>");
                bool conflict = savedConflicts.Contains(group);
                foreach (var version in group.Versions)
                {
                    html.Append("<option value=\"").Append(Escape(version.Id)).Append('"');
                    if (!conflict && version.Discs.Any(disc => selected.Contains(disc.Id, StringComparer.Ordinal)))
                        html.Append(" selected");
                    html.Append(">");
                    html.Append(Escape(string.Join(" + ", version.Discs.Select(disc => $"{disc.Title} — {disc.Source}"))));
                    if (version.Ambiguous) html.Append(" (disc set unconfirmed)");
                    if (version.MissingDiscs > 0) html.Append(" (missing ").Append(version.MissingDiscs).Append(" disc(s))");
                    html.Append("</option>");
                }
                html.Append("</select>");
            }
            html.Append("<p class=\"facts\">").Append(Escape(game.Platform)).Append(" · ").Append(Escape(game.TitleId));
            if (group.Versions.Count == 1) html.Append(" · ").Append(Escape(game.Kind.ToUpperInvariant()));
            if (group.Versions.Count == 1 && group.Versions[0].Discs.Count == 1 && game.MediaId is not null)
                html.Append(" · Media ").Append(Escape(game.MediaId));
            if (group.Versions.Count == 1 && group.Versions[0].Discs.Count == 1 && game.DiscNumber > 0 && game.DiscCount > 1)
                html.Append(" · Disc ").Append(game.DiscNumber).Append('/').Append(game.DiscCount);
            if (group.Versions.Count == 1 && game.Region is not null) html.Append(" · ").Append(Escape(game.Region));
            if (group.Versions.Count == 1 && game.Rating is not null) html.Append(" · ESRB ").Append(Escape(game.Rating));
            if (group.Versions.Count == 1 && group.Versions[0].Discs.Count == 1 && game.SourceBytes is > 0)
                html.Append(" · ").Append((game.SourceBytes.Value / 1073741824d).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)).Append(" GiB");
            html.Append("</p>");
            if (group.Versions.Count == 1 && game.Publisher is not null) html.Append("<p>").Append(Escape(game.Publisher)).Append("</p>");
            if (group.Versions.Count == 1 && game.Description is not null) html.Append("<p>").Append(Escape(game.Description)).Append("</p>");
            if (game.AvailableContent.Count > 0)
            {
                html.Append("<details><summary>Available content (").Append(game.AvailableContent.Count).Append(")</summary><ul>");
                foreach (var content in game.AvailableContent)
                    html.Append("<li>").Append(Escape(content.Name)).Append(" — ").Append(Escape(content.Source)).Append("</li>");
                html.Append("</ul></details>");
            }
            if (!library.AutoLibrary && group.Versions.Count == 1)
                foreach (var disc in group.Versions[0].Discs)
                    html.Append("<p class=\"source\">").Append(Escape(disc.Source)).Append("</p>");
            html.Append("</article>");
        }
        html.Append("</div></fieldset><label><input type=\"checkbox\" name=\"confirm\" value=\"yes\" required> I have stopped using the USB drive.</label><br><button type=\"submit\" name=\"action\" value=\"apply\">")
            .Append(library.AutoLibrary ? "Apply active versions" : "Apply selection")
            .Append("</button></form><h2>Pi status</h2><pre>").Append(Escape(status)).Append("</pre></main><script nonce=\"").Append(nonce).Append("\">").Append(Script).Append("</script></body></html>");
        response.ContentType = "text/html; charset=utf-8";
        await response.WriteAsync(html.ToString());
    }

    public async Task Icon(HttpContext context, string id)
    {
        if (!Authorized(context.Request))
        {
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"X360 NetDrive\", charset=\"UTF-8\"";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        var icon = library.Catalog.FirstOrDefault(game => game.Id == id)?.Icon;
        if (icon is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "image/png";
        await context.Response.Body.WriteAsync(icon, context.RequestAborted);
    }

    private const string Styles = """
        :root { color-scheme: light dark; font-family: system-ui, sans-serif; }
        body { margin: 0; } main { max-width: 90rem; margin: auto; padding: 1rem; }
        fieldset { border: 0; padding: 0; margin: 1rem 0; min-width: 0; }
        legend { font-weight: 700; } .tools { display: flex; flex-wrap: wrap; align-items: center; gap: .75rem; }
        .tools[hidden] { display: none; } .tools fieldset { margin: 0; } input, button { font: inherit; } button { padding: .6rem 1rem; }
        .games { display: grid; grid-template-columns: repeat(auto-fill, minmax(min(100%, 19rem), 1fr)); gap: .75rem; }
        .games.list { grid-template-columns: 1fr; }
        .game { border: 1px solid #888; border-radius: .5rem; padding: .75rem; overflow-wrap: anywhere; }
        .game[hidden] { display: none; } .game img { float: right; object-fit: contain; margin: .25rem; }
        .choice { display: flex; align-items: baseline; gap: .5rem; min-height: 2rem; }
        .title { font-weight: 700; } .facts, .source { font-size: .85rem; } .source { opacity: .8; }
        .game select { display: block; max-width: 100%; font: inherit; }
        pre { white-space: pre-wrap; overflow-wrap: anywhere; }
        """;

    private const string Script = """
        const filter = document.getElementById('filter');
        const mountFilters = document.querySelectorAll('input[name="mount-filter"]');
        const games = document.getElementById('games');
        document.getElementById('tools').hidden = false;
        function updateFilter() {
            const query = filter.value.trim().toLocaleLowerCase();
            const mountFilter = document.querySelector('input[name="mount-filter"]:checked').value;
            for (const game of games.children) {
                const mounted = game.dataset.mounted === 'true';
                const unmounted = games.dataset.auto === 'true' ? game.dataset.conflict === 'true' : !mounted;
                game.hidden = !game.textContent.toLocaleLowerCase().includes(query) ||
                    (mountFilter === 'mounted' && !mounted) ||
                    (mountFilter === 'unmounted' && !unmounted);
            }
        }
        filter.addEventListener('input', updateFilter);
        for (const option of mountFilters)
            option.addEventListener('change', updateFilter);
        filter.addEventListener('keydown', event => {
            if (event.key === 'Enter' && !event.isComposing && event.keyCode !== 229) event.preventDefault();
        });
        for (const view of document.querySelectorAll('input[name="view"]'))
            view.addEventListener('change', () => games.classList.toggle('list', view.value === 'list' && view.checked));
        """;
}
