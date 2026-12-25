using System.Text.RegularExpressions;

namespace Dependencies;

public static class SxsSearcher
{
    public static readonly string WinSxsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "WinSxS");
    public static readonly string WinSxsManifestsDir = Path.Combine(WinSxsDir, "Manifests");
    public static readonly string WinSxsFusionDir = Path.Combine(WinSxsDir, "Fusion");

    public record Result(string Manifest, string Content);

    internal static Result FindManifest(string processor, string name, string token, Version version, string language)
    {
        // FindLegacyManifest first, because there are: 
        // C:\Windows\WinSxS\amd64_microsoft.vc90.crt_1fc8b3b9a1e18e3b_9.0.30729.9635_none_08e2c157a83ed5da\msvcr90.dll
        // C:\Windows\WinSxS\Fusion\amd64_microsoft.vc90.crt_1fc8b3b9a1e18e3b_none_a28692199dcba471\9.0\9.0.30729.6161\msvcr90.dll
        return FindLegacyManifest(processor, name, token, version, language)
            ?? FindFusionManifest(processor, name, token, version, language);
    }

    // WinSxS shortens long assembly names by replacing the middle with two dots.
    private static string ShortName(string name, int length) =>
        name.Length <= length ? name : name[..(length / 2 - 1)] + ".." + name[^(length / 2 - 1)..];

    // Find legacy style SxS manifest file and content directory, e.g.,
    // Manifest: "C:\Windows\WinSxS\Manifests\x86_microsoft.vc90.crt_1fc8b3b9a1e18e3b_9.0.30729.9635_none_508ff82ebcbafee0.manifest"
    // Content: "C:\Windows\WinSxS\x86_microsoft.vc90.crt_1fc8b3b9a1e18e3b_9.0.30729.9635_none_508ff82ebcbafee0"
    private static Result FindLegacyManifest(string processor, string name, string token, Version version, string language)
    {
        name = name.ToLowerInvariant();
        foreach (var variant in new[] { ShortName(name, 40), ShortName(name, 64), name }.Distinct())
        {
            var prefix = $"{processor}_{variant}_{token}_{version.Major}.{version.Minor}";
            var pattern = new Regex($@"^{Regex.Escape(prefix)}\.(\d+)\.(\d+)_([\w-]+)_[a-f0-9]+\.manifest$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            string best = null;
            (int Build, int Patch) highest = (-1, -1);
            foreach (var path in Directory.EnumerateFiles(WinSxsManifestsDir, $"{prefix}.*.manifest"))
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

            if (best != null)
            {
                var fileName = Path.GetFileNameWithoutExtension(best);
                var content = Path.Combine(SxsSearcher.WinSxsDir, fileName);
                return new Result(best, content);
            }
        }
        return null;
    }

    // Find in new SxS layout of Windows 11, e.g.,
    // Manifest: "C:\Windows\WinSxS\Fusion\x86_microsoft.vc90.crt_1fc8b3b9a1e18e3b_none_ea33c8f0b247cd77\9.0\9.0.30729.6161\x86_microsoft.vc90.crt_1fc8b3b9a1e18e3b_9.0.30729.6161_none_50934f2ebcb7eb57.manifest"
    // Content: "C:\Windows\WinSxS\Fusion\x86_microsoft.vc90.crt_1fc8b3b9a1e18e3b_none_ea33c8f0b247cd77\9.0\9.0.30729.6161"
    private static Result FindFusionManifest(string processor, string name, string token, Version version, string language)
    {
        if (!Directory.Exists(WinSxsFusionDir))
            return null;

        name = name.ToLowerInvariant();
        foreach (var variant in new[] { ShortName(name, 40), ShortName(name, 64), name }.Distinct())
        {
            var prefix = $"{processor}_{variant}_{token}";
            var pattern = new Regex($@"^{Regex.Escape(prefix)}_([\w-]+)_[a-f0-9]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            var versionMain = $"{version.Major}.{version.Minor}";
            var patternVersionFull = new Regex($@"^{Regex.Escape(versionMain)}\.(\d+)\.(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            foreach (var path in Directory.EnumerateDirectories(WinSxsFusionDir, $"{prefix}_*"))
            {
                var pathVersionMain = Path.Combine(path, versionMain);
                if (!Directory.Exists(pathVersionMain))
                    continue;

                var match = pattern.Match(Path.GetFileName(path));
                if (!match.Success)
                    continue;
                var langFound = match.Groups[1].Value;
                if (!MatchesLanguage(language, langFound))
                    continue;

                string bestManifest = null;
                (int Build, int Patch) highest = (-1, -1);
                foreach (var pathContent in Directory.EnumerateDirectories(pathVersionMain, $"{versionMain}.*"))
                {
                    var versionFull = Path.GetFileName(pathContent);
                    var matchversionFull = patternVersionFull.Match(versionFull);
                    if (!matchversionFull.Success ||
                        !int.TryParse(matchversionFull.Groups[1].Value, out var build) || !int.TryParse(matchversionFull.Groups[2].Value, out var patch))
                        continue;

                    if ((build, patch).CompareTo(highest) <= 0)
                        continue;

                    var prefixManifest = $"{processor}_{variant}_{token}_{version.Major}.{version.Minor}.{build}.{patch}_{langFound}";
                    var manifest = Directory.EnumerateFiles(pathContent, $"{prefixManifest}_*.manifest").FirstOrDefault();

                    if (manifest == null)
                        continue;

                    highest = (build, patch);
                    bestManifest = manifest;
                }

                if (bestManifest != null)
                {
                    var content = Path.GetDirectoryName(bestManifest);
                    return new Result(bestManifest, content);
                }
            }
        }
        return null;
    }

    private static bool MatchesLanguage(string requested, string actual) => requested?.ToLowerInvariant() switch
    {
        "*" => true,
        null or "" or "neutral" => actual is "none" or "x-ww",
        _ => string.Equals(requested, actual, StringComparison.OrdinalIgnoreCase)
    };
}
