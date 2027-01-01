using System.Diagnostics;
using System.Globalization;

namespace X360NetDrive.Server.Storage;

/// <summary>
/// Writes the reads of source files to a tab-separated file, one line each: milliseconds since the trace
/// began, how long the read took, the offset, the length, and the file's path relative to the library root.
/// Only reads shorter than <see cref="LargestTracedRead"/> are written. Those are the scattered reads that cost
/// a seek; the long sequential reads that hash an image would fill the file with lines that say nothing new.
/// </summary>
internal sealed class ReadTracer : IDisposable
{
    public const int LargestTracedRead = 1024 * 1024;

    private readonly object gate = new();
    private readonly StreamWriter writer;
    private readonly (string Path, string? Label)[] roots;
    private readonly long began = Stopwatch.GetTimestamp();
    private bool disposed;

    public ReadTracer(string path, string libraryRoot) : this(path, [libraryRoot])
    {
    }

    /// <summary>With several library roots, a file is named by the label of the root it is under, as the library names it.</summary>
    public ReadTracer(string path, IReadOnlyList<string> libraryRoots)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        writer = new StreamWriter(path, append: false) { NewLine = "\n" };
        roots = [.. Library.RootLabels.Prepare(libraryRoots)];
        writer.WriteLine("started_ms\tduration_ms\toffset\tlength\tfile");
    }

    private string NameOf(string file)
    {
        foreach (var (root, label) in roots)
        {
            string relative = Path.GetRelativePath(root, file);
            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                return Library.RootLabels.Name(label, relative.Replace(Path.DirectorySeparatorChar, '/'));
        }
        return file;
    }

    public void Record(string file, long offset, int length, TimeSpan duration)
    {
        if (length >= LargestTracedRead)
            return;
        double started = Stopwatch.GetElapsedTime(began).TotalMilliseconds - duration.TotalMilliseconds;
        string relative = NameOf(file);
        lock (gate)
        {
            // A read that was under way when tracing stopped has nowhere to be written.
            if (!disposed)
                writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{started:F3}\t{duration.TotalMilliseconds:F3}\t{offset}\t{length}\t{relative}"));
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            writer.Dispose();
        }
    }
}
