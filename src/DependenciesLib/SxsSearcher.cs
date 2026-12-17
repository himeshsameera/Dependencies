using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Dependencies;

public static class SxsSearcher
{
    public static readonly string WinSxsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "WinSxS");
    public static readonly string WinSxsManifestDir = Path.Combine(WinSxsDir, "Manifests");

    // WinSxS shortens long assembly names by replacing the middle with two dots.
    private static string ShortName(string name, int length) =>
        name.Length <= length ? name : name[..(length / 2 - 1)] + ".." + name[^(length / 2 - 1)..];

    internal static string FindManifest(string processor, string name, string token, Version version, string language)
    {
        name = name.ToLowerInvariant();
        foreach (var variant in new[] { ShortName(name, 40), ShortName(name, 64), name }.Distinct())
        {
            string prefix = $"{processor}_{variant}_{token}_{version.Major}.{version.Minor}";
            var pattern = new Regex($@"^{Regex.Escape(prefix)}\.(\d+)\.(\d+)_([\w-]+)_[a-f0-9]+\.manifest$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            string best = null;
            (int Build, int Patch) highest = (-1, -1);
            foreach (string path in Directory.EnumerateFiles(WinSxsManifestDir, prefix + ".*.manifest"))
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
                return best;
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
