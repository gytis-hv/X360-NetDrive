using System.Globalization;

namespace X360NetDrive.Server.Library;

/// <summary>Plain-text renderings of scan progress, shared by the library page and the console.</summary>
public static class ScanText
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    /// <summary>A size with a sensible unit: <c>812 MB</c>, <c>3.5 TB</c>.</summary>
    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        string format = unit == 0 || value >= 100 ? "F0" : "F1";
        return string.Create(Culture, $"{value.ToString(format, Culture)} {units[unit]}");
    }

    /// <summary>A length of time that reads well for both seconds and hours: <c>45 s</c>, <c>12 min 5 s</c>, <c>9 h 20 min</c>.</summary>
    public static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
            span = TimeSpan.Zero;
        if (span.TotalSeconds < 1)
            return string.Create(Culture, $"{span.TotalMilliseconds:F0} ms");
        if (span.TotalSeconds < 10)
            return string.Create(Culture, $"{span.TotalSeconds:F1} s");
        if (span.TotalMinutes < 1)
            return string.Create(Culture, $"{span.TotalSeconds:F0} s");
        if (span.TotalHours < 1)
            return string.Create(Culture, $"{(int)span.TotalMinutes} min {span.Seconds} s");
        if (span.TotalDays < 1)
            return string.Create(Culture, $"{(int)span.TotalHours} h {span.Minutes} min");
        return string.Create(Culture, $"{(int)span.TotalDays} d {span.Hours} h");
    }

    /// <summary>One line: <c>12 of 500 ISOs, 120 GB of 3.5 TB, reading at 63 MB/s, about 14 h 2 min left</c>.</summary>
    public static string Describe(ScanProgressSnapshot progress)
    {
        var text = string.Create(Culture, $"{progress.Done} of {progress.Total} ISO images");
        if (progress.TotalBytes > 0)
            text += $", {Bytes(progress.DoneBytes)} of {Bytes(progress.TotalBytes)}";
        if (progress.HashBytesPerSecond is > 0 and var rate)
            text += $", reading new images at {Bytes((long)rate)}/s";
        if (progress.Eta is { } eta && progress.Done < progress.Total)
            text += $", about {Duration(eta)} left";
        return text;
    }
}
