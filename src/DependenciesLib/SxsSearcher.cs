using System.Text.RegularExpressions;

namespace Dependencies;

public static class SxsSearcher
{
    public static readonly string WinSxsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "WinSxS");
    public static readonly string WinSxsManifestDir = ManifestDirectory(WinSxsDir);

    internal sealed record ManifestLocation(string ManifestPath, string ContentDirectory);

    private static string ManifestDirectory(string root) => Path.Combine(root, "Manifests");

    // WinSxS shortens long assembly names by replacing the middle with two dots.
    private static string ShortName(string name, int length) =>
        name.Length <= length ? name : name[..(length / 2 - 1)] + ".." + name[^(length / 2 - 1)..];

    internal static ManifestLocation FindManifest(string processor, string name, string token, Version version, string language,
        string winSxsDir = null)
    {
        winSxsDir ??= WinSxsDir;
        var manifestDir = ManifestDirectory(winSxsDir);
        name = name.ToLowerInvariant();
        var identities = new[] { ShortName(name, 40), ShortName(name, 64), name }
            .Distinct().Select(variant => $"{processor}_{variant}_{token}").ToArray();
        var majorMinor = version.ToString(2);

        // A matching system assembly takes precedence over a Fusion redistributable.
        foreach (var identity in identities)
        {
            var prefix = $"{identity}_{majorMinor}";
            var files = Directory.EnumerateFiles(manifestDir, prefix + ".*.manifest");
            if (FindBestManifest(files, prefix, language) is { } path)
                return new(path, Path.Combine(winSxsDir, Path.GetFileNameWithoutExtension(path)));
        }

        var fusionDir = Path.Combine(winSxsDir, "Fusion");
        if (!Directory.Exists(fusionDir))
            return null;

        foreach (var identity in identities)
        {
            var files = EnumerateFusionManifests(fusionDir, identity, majorMinor, language);
            if (FindBestManifest(files, $"{identity}_{majorMinor}", language) is { } path)
                return new(path, Path.GetDirectoryName(path));
        }
        return null;
    }

    // Fusion stores manifests beside their DLLs in <identity>_<language>_<hash>\<major.minor>\<version>.
    private static IEnumerable<string> EnumerateFusionManifests(string fusionDir, string identity, string majorMinor, string language)
    {
        var pattern = new Regex($@"^{Regex.Escape(identity)}_([\w-]+)_[a-f0-9]+$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (var directory in Directory.EnumerateDirectories(fusionDir, identity + "_*"))
        {
            var match = pattern.Match(Path.GetFileName(directory));
            var root = Path.Combine(directory, majorMinor);
            if (!match.Success || !MatchesLanguage(language, match.Groups[1].Value) || !Directory.Exists(root))
                continue;

            foreach (var versionDir in Directory.EnumerateDirectories(root, majorMinor + ".*"))
            {
                var prefix = $"{identity}_{Path.GetFileName(versionDir)}_{match.Groups[1].Value}_";
                foreach (var path in Directory.EnumerateFiles(versionDir, prefix + "*.manifest"))
                    yield return path;
            }
        }
    }

    private static string FindBestManifest(IEnumerable<string> files, string prefix, string language)
    {
        var pattern = new Regex($@"^{Regex.Escape(prefix)}\.(\d+)\.(\d+)_([\w-]+)_[a-f0-9]+\.manifest$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        string best = null;
        (int Build, int Patch) highest = (-1, -1);
        foreach (var path in files)
        {
            var match = pattern.Match(Path.GetFileName(path));
            if (!match.Success || !MatchesLanguage(language, match.Groups[3].Value) ||
                !int.TryParse(match.Groups[1].Value, out var build) || !int.TryParse(match.Groups[2].Value, out var patch))
                continue;

            if ((build, patch).CompareTo(highest) > 0)
            {
                highest = (build, patch);
                best = path;
            }
        }
        return best;
    }

    private static bool MatchesLanguage(string requested, string actual) => requested?.ToLowerInvariant() switch
    {
        "*" => true,
        null or "" or "neutral" => actual is "none" or "x-ww",
        _ => string.Equals(requested, actual, StringComparison.OrdinalIgnoreCase)
    };
}
