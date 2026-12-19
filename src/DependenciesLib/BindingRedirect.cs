using System.Xml;
using System.Xml.Linq;

namespace Dependencies;

internal sealed record BindingRedirect(string Name, string Token, string Culture, string AppliesTo,
    Version Minimum, Version Maximum, Version Target)
{
    public bool Matches(string name, AssemblyIdentity identity, Version runtime) =>
        (AppliesTo == null || AppliesTo.Equals($"v{runtime.Major}.{runtime.Minor}", StringComparison.OrdinalIgnoreCase) ||
            AppliesTo.Equals(runtime.Major == 2 ? "v2.0.50727" : "v4.0.30319", StringComparison.OrdinalIgnoreCase)) &&
        string.Equals(Name, name, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Token, identity.PublicKeyToken, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Culture, identity.Culture, StringComparison.OrdinalIgnoreCase) &&
        identity.Version >= Minimum && identity.Version <= Maximum;

    public static List<BindingRedirect> Read(string path)
    {
        if (!File.Exists(path))
            return [];

        XDocument config;
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = XmlReader.Create(stream);
            config = XDocument.Load(reader);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            // An unreadable application config should not hide exact matches.
            return [];
        }

        XNamespace ns = "urn:schemas-microsoft-com:asm.v1";
        var rules = new List<BindingRedirect>();
        foreach (var assembly in config.Elements("configuration").Elements("runtime")
            .Elements(ns + "assemblyBinding").Elements(ns + "dependentAssembly"))
        {
            var identity = assembly.Element(ns + "assemblyIdentity");
            var appliesTo = (string)assembly.Parent.Attribute("appliesTo");
            var name = (string)identity?.Attribute("name");
            var token = (string)identity?.Attribute("publicKeyToken");
            var culture = (string)identity?.Attribute("culture") ?? "";
            if (culture.Equals("neutral", StringComparison.OrdinalIgnoreCase))
                culture = "";

            foreach (var redirect in assembly.Elements(ns + "bindingRedirect"))
            {
                var range = ((string)redirect.Attribute("oldVersion"))?.Split('-', 2);
                if (range == null || !TryVersion(range[0], out var minimum) || !TryVersion(range[^1], out var maximum) ||
                    !TryVersion((string)redirect.Attribute("newVersion"), out var target))
                    continue;

                rules.Add(new(name, token, culture, appliesTo, minimum, maximum, target));
            }
        }
        return rules;
    }

    private static bool TryVersion(string text, out Version version) =>
        Version.TryParse(text, out version) && version.Major <= ushort.MaxValue && version.Minor <= ushort.MaxValue &&
        version.Build is >= 0 and <= ushort.MaxValue && version.Revision is >= 0 and <= ushort.MaxValue;
}
