using System.Globalization;
using System.Net;
using System.Text;
using X360NetDrive.Server.Pis;
using X360NetDrive.Server.Library;

namespace X360NetDrive.Server.Http;

/// <summary>Renders the library page. Pure view: no I/O, no request state.</summary>
internal static class LibraryPageHtml
{
    private static string Escape(string value) => WebUtility.HtmlEncode(value);

    public static string Render(LibraryHost host, string nonce, IReadOnlyList<PiLinkStatus> pis, bool discovers,
        string piSetupToken, IReadOnlyList<PiAddress>? configured = null, bool settingsSaved = false)
    {
        const string pageTitle = "Library";
        var html = new StringBuilder("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>")
            .Append(pageTitle).Append(" | X360 NetDrive</title><style nonce=\"")
            .Append(nonce).Append("\">").Append(Styles).Append("</style></head><body><main><h1>").Append(pageTitle).Append("</h1>");
        AppendPis(html, pis, discovers, indexing: host.Newest is null);
        AppendPiSettings(html, piSetupToken, configured ?? [], settingsSaved);
        AppendPiSetup(html, piSetupToken);

        if (host.Library is { } library)
            AppendLibrary(html, library);
        else
        {
            html.Append("<h2>Games</h2><p role=\"status\">Indexing the library: ")
                .Append(Escape(ScanText.Describe(host.Progress.Snapshot())))
                .Append(". Reload this page to follow progress.</p>");
            if (host.Newest is { Games.Count: > 0 } partial)
                html.Append("<p>The ").Append(partial.Games.Count)
                    .Append(" ISO game(s) indexed so far are available to Pis. They are given more, when their drive is idle, as indexing goes on.</p>");
        }

        html.Append("</main><script nonce=\"").Append(nonce).Append("\">").Append(Script).Append("</script></body></html>");
        return html.ToString();
    }

    private static void AppendPiSettings(StringBuilder html, string token, IReadOnlyList<PiAddress> addresses, bool saved)
    {
        html.Append("<section class=\"setup\" aria-labelledby=\"pi-settings-title\"><h2 id=\"pi-settings-title\">Pi connection settings</h2>");
        if (saved)
            html.Append("<p role=\"status\">Pi settings saved. Connections are being updated.</p>");
        html.Append("<p>Changes apply immediately and disconnect currently connected Pis. Update each Pi if its key changes. Use only on a trusted network; this page uses plain HTTP.</p>")
            .Append("<form method=\"post\" action=\"/settings/pis\" aria-labelledby=\"pi-settings-title\">")
            .Append("<label for=\"pi-addresses\">Pi addresses</label>")
            .Append("<span id=\"pi-addresses-hint\">Comma-separated hostnames or IPv4 addresses, optionally with ports. Leave blank for automatic discovery.</span>")
            .Append("<input id=\"pi-addresses\" name=\"addresses\" type=\"text\" maxlength=\"2048\" autocomplete=\"off\" autocorrect=\"off\" autocapitalize=\"none\" spellcheck=\"false\" aria-describedby=\"pi-addresses-hint\" value=\"")
            .Append(Escape(string.Join(", ", addresses))).Append("\">")
            .Append("<label for=\"pi-key\">Replace Pi key</label>")
            .Append("<span id=\"pi-key-hint\">Leave blank to keep the current key. A replacement must have 32–128 ASCII letters, digits, underscores or hyphens.</span>")
            .Append("<input id=\"pi-key\" name=\"piKey\" type=\"password\" autocomplete=\"new-password\" minlength=\"32\" maxlength=\"128\" pattern=\"[A-Za-z0-9_\\x2D]{32,128}\" aria-describedby=\"pi-key-hint\">")
            .Append("<input type=\"hidden\" name=\"csrf\" value=\"").Append(Escape(token)).Append("\">")
            .Append("<button type=\"submit\">Save Pi settings</button></form></section>");
    }

    private static void AppendPiSetup(StringBuilder html, string token)
    {
        html.Append("<section class=\"setup\" aria-labelledby=\"pi-setup-title\"><h2 id=\"pi-setup-title\">Prepare a Raspberry Pi</h2>")
            .Append("<p>Download the two files to the Pi's <code>bootfs</code> partition. The archive contains the Pi link key and Wi-Fi password; keep it private. ")
            .Append("Use this only on a trusted network because this page uses plain HTTP.</p>")
            .Append("<form method=\"post\" action=\"/setup/pi\" aria-labelledby=\"pi-setup-title\">")
            .Append("<label for=\"wifi-ssid\">Wi-Fi network name (SSID)</label>")
            .Append("<input id=\"wifi-ssid\" name=\"ssid\" type=\"text\" maxlength=\"32\" autocomplete=\"on\" autocorrect=\"off\" autocapitalize=\"none\" spellcheck=\"false\" required>")
            .Append("<label for=\"wifi-password\">Wi-Fi password</label>")
            .Append("<span id=\"wifi-password-hint\">Leave blank for an open network.</span>")
            .Append("<input id=\"wifi-password\" name=\"password\" type=\"password\" maxlength=\"64\" autocomplete=\"new-password\" aria-describedby=\"wifi-password-hint\">")
            .Append("<label for=\"wifi-country\">Wi-Fi country code</label>")
            .Append("<span id=\"wifi-country-hint\">Two letters, for example US or LT.</span>")
            .Append("<input id=\"wifi-country\" name=\"country\" type=\"text\" maxlength=\"2\" pattern=\"[A-Za-z]{2}\" autocorrect=\"off\" autocapitalize=\"characters\" spellcheck=\"false\" aria-describedby=\"wifi-country-hint\" required>")
            .Append("<input type=\"hidden\" name=\"csrf\" value=\"").Append(Escape(token)).Append("\">")
            .Append("<button type=\"submit\">Download Pi setup files</button></form></section>");
    }

    /// <summary>Every Pi this server serves or has tried to. Nothing here is a control: Pis are connected automatically.</summary>
    private static void AppendPis(StringBuilder html, IReadOnlyList<PiLinkStatus> pis, bool discovers, bool indexing)
    {
        html.Append("<h2>Pis</h2>");
        if (pis.Count == 0)
        {
            html.Append("<p role=\"status\">").Append(
                indexing ? "Pis are connected when indexing has finished."
                : discovers ? "No Pi holding this server's key has answered yet. The server keeps looking; a Pi answers once it has joined this network."
                : "Connecting.").Append("</p>");
            return;
        }
        html.Append("<table><thead><tr><th scope=\"col\">Pi</th><th scope=\"col\">State</th><th scope=\"col\">Since</th><th scope=\"col\">Read</th></tr></thead><tbody>");
        foreach (var pi in pis)
        {
            html.Append("<tr><th scope=\"row\">").Append(Escape(pi.Pi.ToString())).Append("</th><td>").Append(Escape(pi.Detail))
                .Append("</td><td>").Append(pi.Since.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append("</td><td>");
            if (pi.State == PiLinkState.Serving)
                html.Append((pi.BytesRead / 1048576d).ToString("0.#", CultureInfo.InvariantCulture)).Append(" MiB");
            html.Append("</td></tr>");
        }
        html.Append("</tbody></table><p>Pis are connected automatically and reconnected when a connection ends. Reload to update.</p>");
    }

    private static void AppendLibrary(StringBuilder html, GameLibrary library)
    {
        html.Append("<h2>Games</h2><p>Everything the server can expose is on the drive. ")
            .Append("When two sources produce the same package path only one is exposed, and the other is listed under Excluded sources. ")
            .Append("Add-ons and updates are exposed for every title. The Xbox may merge entries sharing a title ID.</p>");
        AppendList(html, "Library warnings", library.Warnings, w => $"{Escape(w.Source)}: {Escape(w.Reason)}");
        AppendList(html, "Excluded sources", library.Excluded, e => $"{Escape(e.Source)}: {Escape(e.Reason)}");
        AppendList(html, "Duplicate GOD sources", library.Duplicates,
            d => $"{Escape(d.Source)} — using {Escape(d.CanonicalSource)}. {Escape(d.Reason)}");
        html.Append("<div class=\"tools\" id=\"tools\" hidden><label for=\"filter\">Search games</label> <input type=\"search\" id=\"filter\" autocomplete=\"off\"> ")
            .Append("<fieldset><legend>View</legend><label><input type=\"radio\" name=\"view\" value=\"cards\" checked> Cards</label> <label><input type=\"radio\" name=\"view\" value=\"list\"> List</label></fieldset></div>")
            .Append("<div class=\"games\" id=\"games\">");
        foreach (var group in library.GameGroups)
            AppendGame(html, group);
        html.Append("</div>");
    }

    private static void AppendGame(StringBuilder html, GameGroup group)
    {
        var game = group.Versions.SelectMany(version => version.Discs).FirstOrDefault(disc => disc.HasIcon)
            ?? group.Versions[0].Discs[0];
        html.Append("<article class=\"game\">");
        if (game.HasIcon)
            html.Append("<img src=\"/icon/").Append(Escape(game.Id)).Append("\" alt=\"\" width=\"64\" height=\"64\" loading=\"lazy\">");
        html.Append("<p class=\"title\">").Append(Escape(group.Title)).Append("</p>");
        foreach (var version in group.Versions)
            AppendVersion(html, version);
        AppendFacts(html, group, game);
        AppendAddOns(html, game.AvailableContent);
        html.Append("</article>");
    }

    private static void AppendVersion(StringBuilder html, GameVersion version)
    {
        foreach (var disc in version.Discs)
            html.Append("<p class=\"source\">").Append(Escape(disc.Source)).Append("</p>");
        if (version.Ambiguous)
            html.Append("<p>Disc set could not be matched automatically; each disc is exposed on its own.</p>");
        if (version.MissingDiscs > 0)
            html.Append("<p>Missing discs: ").Append(version.MissingDiscs).Append("</p>");
    }

    /// <summary>
    /// Platform and title ID always; the remaining details only when they describe the whole group,
    /// that is, when it is a single version (and, for per-disc facts, a single disc).
    /// </summary>
    private static void AppendFacts(StringBuilder html, GameGroup group, CatalogGame game)
    {
        bool single = group.Versions.Count == 1;
        bool singleDisc = single && group.Versions[0].Discs.Count == 1;
        html.Append("<p class=\"facts\">").Append(Escape(game.Platform)).Append(" · ").Append(Escape(game.TitleId));
        if (single) html.Append(" · ").Append(Escape(game.Kind.ToUpperInvariant()));
        if (singleDisc && game.MediaId is not null)
            html.Append(" · Media ").Append(Escape(game.MediaId));
        if (singleDisc && game.DiscNumber > 0 && game.DiscCount > 1)
            html.Append(" · Disc ").Append(game.DiscNumber).Append('/').Append(game.DiscCount);
        if (single && game.Region is not null) html.Append(" · ").Append(Escape(game.Region));
        if (single && game.Rating is not null) html.Append(" · ESRB ").Append(Escape(game.Rating));
        if (singleDisc && game.SourceBytes is > 0)
            html.Append(" · ").Append((game.SourceBytes.Value / 1073741824d).ToString("0.##", CultureInfo.InvariantCulture)).Append(" GiB");
        html.Append("</p>");
        if (single && game.Publisher is not null) html.Append("<p>").Append(Escape(game.Publisher)).Append("</p>");
        if (single && game.Description is not null) html.Append("<p>").Append(Escape(game.Description)).Append("</p>");
    }

    private static void AppendAddOns(StringBuilder html, IReadOnlyList<AvailableContent> addOns) =>
        AppendList(html, "Available content", addOns, content => $"{Escape(content.Name)} — {Escape(content.Source)}");

    private static void AppendList<T>(StringBuilder html, string title, IReadOnlyCollection<T> entries, Func<T, string> encodedItem)
    {
        if (entries.Count == 0)
            return;
        html.Append("<details><summary>").Append(title).Append(" (").Append(entries.Count).Append(")</summary><ul>");
        foreach (var entry in entries)
            html.Append("<li>").Append(encodedItem(entry)).Append("</li>");
        html.Append("</ul></details>");
    }

    private const string Styles = """
        :root { color-scheme: light dark; font-family: system-ui, sans-serif; }
        body { margin: 0; } main { max-width: 90rem; margin: auto; padding: 1rem; }
        fieldset { border: 0; padding: 0; margin: 1rem 0; min-width: 0; }
        legend { font-weight: 700; } .tools { display: flex; flex-wrap: wrap; align-items: center; gap: .75rem; margin: 1rem 0; }
        .setup { max-width: 32rem; margin-block: 2rem; } .setup label, .setup input { display: block; }
        .setup label { font-weight: 700; margin-top: 1rem; } .setup input:not([type="hidden"]) { box-sizing: border-box; width: 100%; margin-top: .25rem; padding: .5rem; }
        .setup button { margin-top: 1rem; padding: .5rem .75rem; font: inherit; }
        .tools[hidden] { display: none; } .tools fieldset { margin: 0; } input { font: inherit; }
        table { border-collapse: collapse; } th, td { text-align: left; padding: .25rem 1rem .25rem 0; vertical-align: top; }
        .games { display: grid; grid-template-columns: repeat(auto-fill, minmax(min(100%, 19rem), 1fr)); gap: .75rem; }
        .games.list { grid-template-columns: 1fr; }
        .game { border: 1px solid #888; border-radius: .5rem; padding: .75rem; overflow-wrap: anywhere; }
        .game[hidden] { display: none; } .game img { float: right; object-fit: contain; margin: .25rem; }
        .title { font-weight: 700; } .facts, .source { font-size: .85rem; } .source { opacity: .8; }
        """;

    private const string Script = """
        const filter = document.getElementById('filter');
        const games = document.getElementById('games');
        if (filter && games) {
            document.getElementById('tools').hidden = false;
            filter.addEventListener('input', () => {
                const query = filter.value.trim().toLocaleLowerCase();
                for (const game of games.children)
                    game.hidden = !game.textContent.toLocaleLowerCase().includes(query);
            });
            for (const view of document.querySelectorAll('input[name="view"]'))
                view.addEventListener('change', () => games.classList.toggle('list', view.value === 'list' && view.checked));
        }
        """;
}
