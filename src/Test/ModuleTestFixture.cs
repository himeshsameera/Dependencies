using NUnit.Framework;
using System.IO;
using System.Reflection.PortableExecutable;

namespace Dependencies.Test;

public abstract class ModuleTestFixture
{
    // TestEnvironment gives each parallel test its own fixture instance.
    private DirectoryInfo temporaryDirectory;
    protected string TempDirectory => (temporaryDirectory ??= Directory.CreateTempSubdirectory("Dependencies.")).FullName;
    protected string TempPath(string name) => Path.Combine(TempDirectory, name);

    [TearDown]
    public void CleanUp() => temporaryDirectory?.Delete(recursive: true);

    // AMD64 images avoid the implicit mscoree.dll import of an I386 startup stub.
    protected string WriteModule(string name, params string[] imports) =>
        WriteModule(name, Machine.Amd64, imports);

    protected string WriteModule(string name, Machine architecture, params string[] imports)
    {
        var path = TempPath(name);
        ManagedTestImage.Write(path, architecture, imports: imports);
        return path;
    }

    protected string WriteAssembly(string name, params string[] references)
    {
        var path = TempPath(name + ".dll");
        ManagedTestImage.Write(path, Machine.Amd64, references: references);
        return path;
    }

    private protected static PeDependencies Analyze(string path, int depth = DependencyGraph.UnlimitedDepth)
    {
        var cache = new BinaryCache(PeReadOptions.Dependencies, manifestRoot: path);
        return new PeDependencies(cache, cache.GetBinary(path), depth);
    }

    private protected static PeDependencyItem Import(PeDependencyItem parent, string name) =>
        parent.Dependencies.Single(item => item.ModuleName.Equals(name, StringComparison.OrdinalIgnoreCase));
}
