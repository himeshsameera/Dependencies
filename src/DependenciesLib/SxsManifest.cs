using LibSxS.Delta;
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using IOPath = System.IO.Path;

namespace Dependencies;

public sealed class SxsEntry
{
    public const string UnresolvedPath = "file ???";

    internal SxsEntry(string name, string path)
    {
        Name = name;
        Path = path;
    }

    internal SxsEntry(XElement identity, XElement file, string folder, string processorArch)
    {
        var relativePath = (string)file.Attribute("name") ?? throw new XmlException("File name is missing.");
        if (string.IsNullOrEmpty(processorArch))
            processorArch = (string)identity?.Attribute("processorArchitecture");

        try
        {
            Name = IOPath.GetFileName(relativePath);
            var loadFrom = (string)file.Attribute("loadFrom");
            Path = string.IsNullOrEmpty(loadFrom)
                ? IOPath.Combine(folder, relativePath)
                : ResolveLoadFrom(folder, Name, loadFrom, processorArch);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            // Keep the entry so a malformed redirect still blocks normal DLL search.
            Name ??= relativePath;
            Path = UnresolvedPath;
        }

        Version = (string)identity?.Attribute("version") ?? "";
        Type = (string)identity?.Attribute("type") ?? "";
        PublicKeyToken = (string)identity?.Attribute("publicKeyToken") ?? "";
    }

    private static string ResolveLoadFrom(string folder, string name, string loadFrom, string processorArch)
    {
        var target = Environment.ExpandEnvironmentVariables(loadFrom);
        // Windows appends the DLL name only when loadFrom ends in a path separator.
        if (target.EndsWith(@"\", StringComparison.Ordinal) || target.EndsWith("/", StringComparison.Ordinal))
            target = IOPath.Combine(target, name);

        var path = IOPath.GetFullPath(IOPath.Combine(folder, target));
        // GetFullPath on modern .NET also accepts paths that Windows cannot open.
        if (path.AsSpan(IOPath.GetPathRoot(path).Length).ContainsAny("<>:\"|?*"))
            return UnresolvedPath;

        return Wow64.RedirectSystemPath(path, processorArch);
    }

    public string Name { get; }
    public string Path { get; }
    public string Version { get; } = "";
    public string Type { get; } = "";
    public string PublicKeyToken { get; } = "";
}

public sealed class SxsEntries : List<SxsEntry>
{
    public bool HasError { get; internal set; }
}

public static class SxsManifest
{
    private static readonly XNamespace AssemblyV3 = "urn:schemas-microsoft-com:asm.v3";

    private static SxsEntries ResolveAssembly(XElement identity, string folder, string executable, string processor)
    {
        var name = (string)identity.Attribute("name") ?? throw new XmlException("Assembly name is missing.");
        if (identity.Attribute("publicKeyToken") is { } token &&
            Version.TryParse((string)identity.Attribute("version"), out var version))
        {
            var arch = ((string)identity.Attribute("processorArchitecture"))?.ToLowerInvariant() switch
            {
                null or "*" or "$(build.arch)" => processor,
                "amd64" or "x86" or "wow64" or "msil" or "arm" or "arm64" => identity.Attribute("processorArchitecture").Value,
                _ => null
            };

            var manifest = arch == null ? null : SxsSearcher.FindManifest(arch, name, token.Value, version,
                (string)identity.Attribute("language"));
            if (manifest != null)
            {
                var directory = Path.GetFileNameWithoutExtension(manifest.ManifestPath);
                var local = Path.Combine(folder, executable + ".local", directory);
                var content = Directory.Exists(local) ? local : manifest.ContentDirectory;
                return ReadDependencies(manifest.ManifestPath, content, executable, processor);
            }
        }

        // Probe a private DLL before its manifest, first beside the application and then in its named subfolder.
        foreach (var directory in new[] { folder, Path.Combine(folder, name) })
        {
            var path = Path.Combine(directory, name);
            if (File.Exists(path))
                return [new SxsEntry(Path.GetFileName(path), path)];
            if (File.Exists(path + ".dll"))
                return [new SxsEntry(Path.GetFileName(path) + ".dll", path + ".dll")];
            if (File.Exists(path + ".manifest"))
                return ReadDependencies(path + ".manifest", directory, executable, processor);
        }

        return [new SxsEntry(name, SxsEntry.UnresolvedPath)];
    }

    private static SxsEntries ReadDependencies(string path, string folder, string executable, string processor)
    {
        using var stream = File.OpenRead(path);
        return ResolveDependencies(ParseSxsManifest(stream, processor), folder, executable, processor);
    }

    private static SxsEntries ResolveDependencies(XDocument document, string folder, string executable, string processor)
    {
        SxsEntries entries = [];
        var ns = document.Root.GetDefaultNamespace();
        foreach (var assembly in document.Descendants(ns + "assembly"))
        {
            var identity = assembly.Element(ns + "assemblyIdentity");
            // A v1 manifest can specify loadFrom on an asmv3:file element.
            foreach (var file in assembly.Elements().Where(file => file.Name == ns + "file" || file.Name == AssemblyV3 + "file"))
                entries.Add(new SxsEntry(identity, file, folder, processor));
        }

        foreach (var identity in document.Descendants(ns + "dependency")
            .Elements(ns + "dependentAssembly").Elements(ns + "assemblyIdentity"))
        {
            entries.AddRange(ResolveAssembly(identity, folder, executable, processor));
        }
        return entries;
    }

    public static string ReadManifest(Stream stream)
    {
        // LibSxS rewrites some uncompressed XML, so only pass it DCM v1 manifests.
        var isDcm = stream.ReadByte() == 'D' && stream.ReadByte() == 'C' &&
                     stream.ReadByte() == 'M' && stream.ReadByte() == 1;
        stream.Position = 0;

        using var decompressed = isDcm ? DeltaAPI.LoadManifest(stream) : null;
        using var reader = new StreamReader(decompressed ?? stream, Encoding.UTF8, true, 1024, leaveOpen: true);
        return reader.ReadToEnd();
    }

    public static XDocument ParseSxsManifest(Stream stream, string processor) =>
        ParseSxsManifest(ReadManifest(stream), processor);

    public static XDocument ParseSxsManifest(string xml, string processor)
    {
        var nsmgr = new XmlNamespaceManager(new NameTable());
        nsmgr.AddNamespace(string.Empty, "urn:schemas-microsoft-com:asm.v1");
        nsmgr.AddNamespace("asmv3", AssemblyV3.NamespaceName);
        var context = new XmlParserContext(null, nsmgr, null, XmlSpace.Preserve);

        // Embedded UTF-8 resources can retain the BOM that StreamReader removes for files.
        // Normalize doubled quotes and substitute SxS macros before parsing XML.
        var manifest = Regex.Replace(xml.TrimStart('\uFEFF'), "\"\"([\\w.]*)\"\"", "\"$1\"")
            .Replace("SXS_PROCESSOR_ARCHITECTURE", $"\"{processor}\"")
            .Replace("SXS_ASSEMBLY_VERSION", "\"\"")
            .Replace("SXS_ASSEMBLY_NAME", "\"\"")
            .TrimStart();

        using var xmlReader = new XmlTextReader(manifest, XmlNodeType.Document, context);
        var document = XDocument.Load(xmlReader);

        // XDocument drops parser-context declarations. Keep the inferred prefix so an asmv3 element can declare a different default namespace for its children.
        if (document.Descendants().Any(element => element.Name.Namespace == AssemblyV3 && element.GetDefaultNamespace() != AssemblyV3 && element.GetPrefixOfNamespace(AssemblyV3) == null))
        {
            document.Root.SetAttributeValue(XNamespace.Xmlns + "asmv3", AssemblyV3.NamespaceName);
        }

        return document;
    }

    public static SxsEntries GetSxsEntries(PeSnapshot image, string processor = null) =>
        GetSxsEntries(image, processor, isDependency: false);

    internal static SxsEntries GetSxsEntries(PeSnapshot image, string processor, bool isDependency)
    {
        var folder = Path.GetDirectoryName(image.Filepath);
        var executable = Path.GetFileName(image.Filepath);
        var external = image.Filepath + ".manifest";
        try
        {
            if (!isDependency && File.Exists(external))
                return ReadDependencies(external, folder, executable, processor ?? FindPe.GetTargetProcessor(image));

            var manifest = isDependency ? image.IsolationAwareManifest : image.Manifest;
            if (manifest.Length == 0)
                return [];

            processor ??= FindPe.GetTargetProcessor(image);
            return ResolveDependencies(ParseSxsManifest(manifest, processor), folder, executable, processor);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException or Win32Exception)
        {
            return new SxsEntries { HasError = true };
        }
    }
}
