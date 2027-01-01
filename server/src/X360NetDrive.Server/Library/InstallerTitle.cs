using System.Text.RegularExpressions;
using X360NetDrive.Server.God;

namespace X360NetDrive.Server.Library;

/// <summary>Derives a short display title for install/add-on discs from their file names.</summary>
internal static class InstallerTitle
{
    private const string Suffix = " [Installer]";

    private static readonly HashSet<string> RegionAndLanguageTags = new(StringComparer.Ordinal)
    {
        "USA", "Europe", "Australia", "World", "Japan",
        "En", "Ja", "Fr", "De", "Es", "It", "Nl", "Pt", "Sv", "No", "Pl", "Ru", "Cs", "Hu", "Zh", "Ko"
    };

    private static readonly HashSet<string> InstallerLabels = new(StringComparer.Ordinal)
    {
        "Install Disc", "Installation Disc", "Content Install Disc", "DLC Installer",
        "Add-On Disc", "Add-On Content Disc"
    };

    public static bool IsExplicit(string source) =>
        source.Contains("install disc", StringComparison.OrdinalIgnoreCase) ||
        source.Contains("installation disc", StringComparison.OrdinalIgnoreCase);

    public static string Make(string source, out bool truncated)
    {
        string title = Path.GetFileNameWithoutExtension(source);
        title = Regex.Replace(title,
            @"\s+-\s+(?:Add-On\s+)?(?:Content\s+)?(?:Installation|Install)\s+Disc(?=\))", "",
            RegexOptions.IgnoreCase);
        title = Regex.Replace(title, @"\s*\(([^()]*)\)", match =>
            IsNoise(match.Groups[1].Value) ? "" : match.Value);
        title = Regex.Replace(title, @"\s+-\s+Game Add-On Pack\s+-\s+", " - ", RegexOptions.IgnoreCase);
        title = Regex.Replace(title, @"\s+-\s+Bonus Content Disc$", " - Bonus", RegexOptions.IgnoreCase);
        title = Regex.Replace(title, @"^(.+?) Triple Pack \(\1(?: - ([^)]+))?\)$",
            match => match.Groups[1].Value + " Triple Pack" +
                (match.Groups[2].Success ? " - " + match.Groups[2].Value : ""));
        return Truncate(title.Trim(), out truncated) + Suffix;
    }

    private static bool IsNoise(string parenthesized)
    {
        string[] parts = parenthesized.Split(',', StringSplitOptions.TrimEntries);
        return parts.All(RegionAndLanguageTags.Contains) ||
            (parts.Length == 1 && InstallerLabels.Contains(parts[0]));
    }

    private static string Truncate(string title, out bool truncated)
    {
        int maxPrefix = GodPackage.MaxTitleCodeUnits - Suffix.Length;
        truncated = title.Length > maxPrefix;
        if (!truncated)
            return title;
        maxPrefix -= 3;
        if (char.IsHighSurrogate(title[maxPrefix - 1]) && char.IsLowSurrogate(title[maxPrefix]))
            maxPrefix--;
        return title[..maxPrefix].TrimEnd() + "...";
    }
}
