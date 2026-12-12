using System.IO;

namespace MCPanel;

// Only materialize files from the pinned Microsoft administrative image.
// Standalone sites, custom applicationhost.config and extra DLLs remain in place.
internal static class ExpressLocalRuntime
{
    private sealed record Entry(string Path, string Hash, bool Required);
    private static readonly Lazy<Dictionary<string, List<Entry>>> Manifest = new(LoadManifest);
    private static string Name(int bits) => bits == 64 ? "IIS Express" : "WowOnly";

    private static Dictionary<string, List<Entry>> LoadManifest()
    {
        var files = new Dictionary<string, List<Entry>>();
        using var stream = typeof(ExpressLocalRuntime).Assembly.GetManifestResourceStream("MCPanel.Express10Hashes")
            ?? throw new InvalidDataException("缺少 IIS Express 文件校验清单。");
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split('|');
            var path = parts[1];
            if (!files.TryGetValue(parts[0], out var entries)) files.Add(parts[0], entries = new());
            var required = path.StartsWith(@"config\schema\", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(@"config\templates\", StringComparison.OrdinalIgnoreCase)
                || path is "iisexpress.exe" or "iisexpress.exe.manifest"
                || (!path.Contains('\\') && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
            entries.Add(new(path, parts[2], required));
        }
        return files;
    }

    private static IEnumerable<string> Candidates(string root, int bits)
    {
        var folder = Name(bits);
        var conventional = Path.Combine(root, "IIS Express");
        var engine = Path.Combine(conventional, "Plus", "runtime");
        yield return Path.Combine(engine, folder);
        yield return Path.Combine(conventional, "Plus", "runtime.previous", folder);
        foreach (var parent in new[] { conventional, Path.Combine(root, "IISExpress"), root })
        {
            yield return Path.Combine(parent, folder);
            yield return Path.Combine(parent, "x" + bits);
            yield return Path.Combine(parent, "IIS Express " + bits);
            yield return parent;
        }
    }

    internal static bool Detected(string root) => new[] { 64, 32 }.SelectMany(bits => Candidates(root, bits))
        .Any(folder => File.Exists(Path.Combine(folder, "iisexpress.exe")));

    private static bool Valid(string folder, Entry entry)
    {
        var path = Path.Combine(folder, entry.Path);
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
        WebDirectorySecurity.RejectReparseAncestors(Path.GetDirectoryName(path)!);
        return FileUtil.ComputeSha256(path) == entry.Hash;
    }

    private static bool Complete(string folder, List<Entry> entries)
    {
        try
        {
            return File.Exists(Path.Combine(folder, "iisexpress.exe"))
                && Valid(folder, entries.Single(e => e.Path == "iisexpress.exe"))
                && entries.Where(e => e.Required && e.Path != "iisexpress.exe").All(e => Valid(folder, e));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    // Return true only if a replacement image is ready to swap in.
    internal static bool Prepare(string root, string stage, IEnumerable<int> requested, Action<string> download)
    {
        var required = requested.ToHashSet();
        var sources = new Dictionary<int, string>();
        foreach (var bits in new[] { 64, 32 })
        {
            if (Directory.Exists(Candidates(root, bits).First())) required.Add(bits);
            var entries = Manifest.Value[Name(bits)];
            var source = Candidates(root, bits).Distinct(StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(folder => Complete(folder, entries));
            if (source != null) sources.Add(bits, source);
        }
        if (sources.Count == 0 || !required.IsSubsetOf(sources.Keys))
        {
            download(stage);
            return true;
        }
        if (sources.All(pair => PathUtil.PathsEqual(pair.Value, Candidates(root, pair.Key).First())))
            return false;

        foreach (var pair in sources)
        {
            var folder = Name(pair.Key);
            foreach (var entry in Manifest.Value[folder])
            {
                if (!entry.Required && !Valid(pair.Value, entry)) continue;
                var target = Path.Combine(stage, folder, entry.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(pair.Value, entry.Path), target);
                if (FileUtil.ComputeSha256(target) != entry.Hash)
                    throw new InvalidDataException($"复制时 IIS Express 文件发生变化：{entry.Path}");
            }
        }
        return true;
    }
}
