using NUnit.Framework;
using System.IO;
using System.Reflection;

namespace Dependencies.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class BindingRedirectTests
{
    private readonly BinaryCache cache = new();
    private readonly Assembly library = typeof(CliWrap.Cli).Assembly;
    private string host;

    [SetUp]
    public void SetUp()
    {
        var directory = Directory.CreateTempSubdirectory("Dependencies.").FullName;
        host = Path.Combine(directory, "Host.exe");
        File.Copy(library.Location, Path.Combine(directory, library.GetName().Name + ".dll"));
        WriteImporter(host);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(Path.GetDirectoryName(host), recursive: true);

    private void WriteImporter(string path) =>
        ManagedTestImage.Write(path, major: 4, references: ["mscorlib"],
            strongReferences: [new(library.FullName) { Version = new Version(1, 0, 0, 0) }]);

    private void WriteConfig(string oldVersion, string name = null, string token = null, string culture = "neutral",
        string target = null, string appliesTo = null)
    {
        var identity = library.GetName();
        token ??= Convert.ToHexString(identity.GetPublicKeyToken());
        var scope = appliesTo == null ? "" : $" appliesTo=\"{appliesTo}\"";
        File.WriteAllText(host + ".config", $"""
            <configuration>
              <runtime>
                <assemblyBinding xmlns="urn:schemas-microsoft-com:asm.v1"{scope}>
                  <dependentAssembly>
                    <assemblyIdentity name="{name ?? identity.Name}" publicKeyToken="{token}" culture="{culture}" />
                    <bindingRedirect oldVersion="{oldVersion}" newVersion="{target ?? identity.Version.ToString()}" />
                  </dependentAssembly>
                </assemblyBinding>
              </runtime>
            </configuration>
            """);
    }

    [TestCase("1.0.0.0")]
    [TestCase("0.0.0.0-1.0.0.0")]
    [TestCase("1.0.0.0-2.0.0.0")]
    public void ApplicationRedirectAppliesToDirectAndTransitiveReferences(string oldVersion)
    {
        WriteConfig(oldVersion);
        var plugin = Path.ChangeExtension(host, ".dll");
        WriteImporter(plugin);
        var root = cache.GetBinary(host);
        var resolver = new ModuleResolver(cache, root);
        var request = root.AssemblyReferences.Single(r => r.Name == library.GetName().Name);
        Assert.That(resolver.ResolveAssembly(root, request).Module?.AssemblyFullName, Is.EqualTo(library.FullName));
        Assert.That(request.Version, Is.EqualTo(new Version(1, 0, 0, 0)));

        var importer = cache.GetBinary(plugin);
        var reference = importer.AssemblyReferences.Single(r => r.Name == request.Name);
        var resolved = resolver.ResolveAssembly(importer, reference);
        Assert.That(resolved.Module?.AssemblyFullName, Is.EqualTo(library.FullName));
        Assert.That(reference.Version, Is.EqualTo(request.Version));
    }

    [TestCase("2.0.0.0-3.0.0.0", null, null, "neutral")]
    [TestCase("1.0.0.0", "Other", null, "neutral")]
    [TestCase("1.0.0.0", null, "0000000000000000", "neutral")]
    [TestCase("1.0.0.0", null, null, "fr")]
    [TestCase("broken", null, null, "neutral")]
    public void RedirectRequiresMatchingIdentityAndRange(string oldVersion, string name, string token, string culture)
    {
        WriteConfig(oldVersion, name, token, culture);
        var root = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, root);
        Assert.That(resolver.Resolve(root.AssemblyReferences.Single(r => r.Name == library.GetName().Name)), Is.Null);
    }

    [Test]
    public void RedirectToAnEarlierVersionProbesTheCorrespondingGacFolder()
    {
        const string name = "Microsoft.Management.Infrastructure";
        const string token = "31bf3856ad364e35";
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET",
            "assembly", "GAC_MSIL", name, $"v4.0_1.0.0.0__{token}", name + ".dll");
        if (!File.Exists(path))
            Assert.Ignore("Microsoft.Management.Infrastructure is not installed.");

        ManagedTestImage.Write(host, major: 4, references: ["mscorlib"], strongReferences:
            [new($"{name}, Version=9.0.0.0, PublicKeyToken={token}")]);
        WriteConfig("9.0.0.0", name, token, target: "1.0.0.0", appliesTo: "v4.0.30319");
        var root = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, root);
        Assert.That(resolver.Resolve(root.AssemblyReferences.Single(r => r.Name == name))?.Filepath,
            Is.EqualTo(path).IgnoreCase);
    }

    [Test]
    public void RedirectForAnEarlierClrDoesNotApply()
    {
        WriteConfig("1.0.0.0", appliesTo: "v2.0.50727");
        var root = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, root);
        Assert.That(resolver.Resolve(root.AssemblyReferences.Single(r => r.Name == library.GetName().Name)), Is.Null);
    }

    [Test]
    public void ExplicitFrameworkRedirectPreventsAutomaticUnification()
    {
        const string token = "b77a5c561934e089";
        ManagedTestImage.Write(host, major: 4, references: ["mscorlib"], strongReferences:
            [new($"System, Version=2.0.0.0, PublicKeyToken={token}")]);
        WriteConfig("2.0.0.0", "System", token, target: "3.0.0.0");
        var root = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, root);
        Assert.That(resolver.Resolve(root.AssemblyReferences.Single(r => r.Name == "System")), Is.Null);
    }

    [Test]
    public void MalformedConfigPreservesExactMatches()
    {
        ManagedTestImage.Write(host, major: 4, references: ["mscorlib"], strongReferences: [library.GetName()]);
        File.WriteAllText(host + ".config", "<configuration>");
        var root = cache.GetBinary(host);
        var resolver = new ManagedAssemblySearch(cache, root);
        var request = root.AssemblyReferences.Single(r => r.Name == library.GetName().Name);
        Assert.That(resolver.Resolve(request)?.AssemblyFullName, Is.EqualTo(library.FullName));
    }
}
