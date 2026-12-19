using NUnit.Framework;
using System.ComponentModel;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace Dependencies.Test;

[TestFixture]
[Apartment(ApartmentState.STA)]
public sealed class ModuleDisplayTests
{
    [Test]
    public void UnresolvedForwarderDoesNotFlagItsParentOrHideARequiredReference()
    {
        const string name = "System.Data.Odbc";
        var image = PeSnapshot.Read(typeof(object).Assembly.Location, PeReadOptions.Headers);
        var parent = new ModuleTreeViewItem(new DisplayModuleInfo(new ModuleData("Root", image, ModuleSearchStrategy.ROOT)));
        var forwarder = new ModuleData(name, null, ModuleSearchStrategy.UnresolvedTypeForwarder, isAssemblyReference: true);
        var child = new ModuleTreeViewItem(new DisplayModuleInfo(forwarder), parent);

        Assert.That(child.Module.ModuleLabel, Is.EqualTo($"{name} (forwarded types only)"));
        Assert.That(child.Module.StatusIcon, Is.EqualTo(IconKind.Forwarded));
        Assert.That(child.Module.Status, Does.Contain("could not be resolved"));
        Assert.That(child.Module.HasErrors, Is.False);
        Assert.That(parent.HasChildErrors, Is.False);

        var required = new ModuleData(name, null, ModuleSearchStrategy.ClrAssembly, isAssemblyReference: true);
        Assert.That(required.ListKey, Is.Not.EqualTo(forwarder.ListKey));
        Assert.That(new DisplayModuleInfo(required).HasErrors, Is.True);
    }

    [Test]
    public void OptionalApiSetSymbolsRemainVisibleWithoutAMissingModule()
    {
        var image = PeSnapshot.Read(Path.Combine(Environment.SystemDirectory, "kernel32.dll"), PeReadOptions.Imports);
        var descriptor = image.Imports.FirstOrDefault(dll => dll.IsDelayLoad() && dll.ImportList.Count > 0);
        if (descriptor == null)
            Assert.Ignore("This kernel32.dll has no delay imports.");

        // Simulate an unavailable host independently of which contracts this Windows version implements.
        var result = new DependencyResult(image);
        var module = new ModuleData(descriptor.Name, null, ModuleSearchStrategy.ApiSetWithoutHost, ModuleFlag.DelayLoad);
        var descriptors = image.Imports.Where(dll => dll.Name.Equals(descriptor.Name, StringComparison.OrdinalIgnoreCase));
        result.AddNativeImport(module, descriptors);
        Assert.That(result.Imports, Is.Empty);
        Assert.That(result.ListedNativeImports, Is.Empty);
        var rows = DependencyImportList.RootImports(result).ToArray();
        Assert.That(rows, Has.Length.EqualTo(descriptors.Sum(dll => dll.ImportList.Count)));
        Assert.That(rows.Select(row => row.StatusIcon), Is.All.EqualTo(IconKind.DelayLoad));
        Assert.That(rows.First().ModuleLabel, Does.Contain("optional"));
    }

    [Test]
    public void ReplacingSortedSymbolsReappliesTheActiveFilter()
    {
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), PeReadOptions.Exports);
        var list = new DependencyCustomListView();
        var rows = image.Exports.Select(export => new DisplayPeExport(export)).ToArray();
        list.ReplaceItems(rows);
        list.Items.SortDescriptions.Add(new SortDescription(nameof(DisplaySymbol.Name), ListSortDirection.Ascending));
        list.FilterText = "DllGetClassObject";
        Assert.That(list.Items, Has.Count.EqualTo(1));

        list.ReplaceItems(rows.Reverse());
        Assert.That(list.Items.Cast<DisplaySymbol>().Single().Name, Is.EqualTo("DllGetClassObject"));
        list.FilterText = "";
        Assert.That(list.Items, Has.Count.EqualTo(rows.Length));
    }

    [Test]
    public void ManagedImportsKeepArchitectureMismatchesIncludingApiSetHosts()
    {
        if (RuntimeInformation.OSArchitecture != Architecture.X64)
            Assert.Ignore("This test needs x64 system DLLs.");

        const string contract = "api-ms-win-core-rtlsupport-l1-1-0.dll";
        var directory = Directory.CreateTempSubdirectory("Dependencies.").FullName;
        try
        {
            var path = Path.Combine(directory, "Arm64.dll");
            ManagedTestImage.Write(path, Machine.Arm64, imports: ["kernel32.dll", contract]);
            var analysis = DependencyAnalysis.Open(path, [], directory);
            var result = analysis.GetDependencies(analysis.Root.Image);
            Assert.That(result.Error, Is.Null);
            foreach (var name in new[] { "kernel32.dll", contract })
            {
                var module = new DisplayModuleInfo(result.Imports.Single(import => import.Name == name));
                Assert.That(module.Location, Is.EqualTo(ModuleSearchStrategy.ArchitectureMismatch));
                Assert.That(module.Flags.HasFlag(ModuleFlag.NotFound), Is.False);
                Assert.That(module.HasErrors, Is.True);
                Assert.That(module.ModuleLabel, Is.EqualTo($"{module.ModuleName} (architecture mismatch)"));
                Assert.That(module.Status, Does.Contain("architecture mismatch"));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase(ModuleSearchStrategy.ArchitectureMismatch, " (architecture mismatch)")]
    [TestCase(ModuleSearchStrategy.NOT_FOUND, "")]
    public void ImportRowsDistinguishArchitectureMismatchesWithoutChangingTheModuleName(ModuleSearchStrategy strategy, string suffix)
    {
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath("changepk.exe"), PeReadOptions.Imports);
        var import = image.Imports.First(dll => !dll.IsDelayLoad()).ImportList.First();
        var module = new ModuleData(import.ModuleName, null, strategy);
        var row = new DisplayPeImport(import, module, found: false);

        Assert.That(row.ModuleLabel, Is.EqualTo(import.ModuleName + suffix));
        Assert.That(row.ModuleName, Is.EqualTo(import.ModuleName));
    }

    [TestCase(ModuleSearchStrategy.NOT_FOUND)]
    [TestCase(ModuleSearchStrategy.ArchitectureMismatch)]
    public void FailedApiSetImportsKeepDistinctHostsInTheModuleList(ModuleSearchStrategy strategy)
    {
        const string contract = "api-ms-win-core-io-l1-1-0.dll";
        var direct = new ModuleData(contract, null, strategy, importerPath: "kernel32.dll");
        var child = new ModuleData(contract, null, strategy, importerPath: "Child.dll");
        var repeated = new ModuleData(contract.ToUpperInvariant(), null, strategy, ModuleFlag.DelayLoad, "Other.dll");

        Assert.That(direct.Host, Is.EqualTo("kernelbase.dll").IgnoreCase);
        Assert.That(child.Host, Is.EqualTo("kernel32.dll").IgnoreCase);
        Assert.That(direct.ListKey, Is.Not.EqualTo(child.ListKey));
        Assert.That(repeated.ListKey, Is.EqualTo(child.ListKey));
    }

    [TestCase(ModuleSearchStrategy.NOT_FOUND, "missing, delay-loaded")]
    [TestCase(ModuleSearchStrategy.ArchitectureMismatch, "architecture mismatch")]
    public void RequiredImportsTakePrecedenceOnlyInTheList(ModuleSearchStrategy strategy, string reason)
    {
        var delayed = new ModuleData("Shared.dll", null, strategy, ModuleFlag.DelayLoad);
        var required = new ModuleData("Shared.dll", null, strategy);
        var entry = new DisplayModuleInfo(delayed);
        var first = new ModuleTreeViewItem(entry, import: delayed);
        // Selecting another importer in the module list discovers the required
        // dependency before its branch is expanded, even without a file path.
        var result = new DependencyResult(PeSnapshot.Read(TestEnvironment.TestDataPath("changepk.exe"), PeReadOptions.Headers));
        result.AddNativeImport(required, []);
        foreach (var import in result.ListedNativeImports)
            entry.IncludeImport(import);
        Assert.That(entry.HasErrors, Is.True);
        Assert.That(entry.Flags.HasFlag(ModuleFlag.DelayLoad), Is.False);
        var second = new ModuleTreeViewItem(entry, import: required);

        Assert.That(first.Module.ModuleLabel, Is.EqualTo($"Shared.dll ({reason})"));
        Assert.That(first.Module.HasErrors, Is.False);
        Assert.That(second.Module.HasErrors, Is.True);
        Assert.That(ModuleTreeViewItem.FindListEntry([first, second], entry), Is.SameAs(second));
    }

    private static ModuleTreeViewItem FixtureNode(string file, ModuleTreeViewItem parent = null, string name = null)
    {
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath(file), PeReadOptions.Headers);
        var strategy = parent == null ? ModuleSearchStrategy.ROOT : ModuleSearchStrategy.ApplicationDirectory;
        return new ModuleTreeViewItem(new DisplayModuleInfo(new ModuleData(name ?? file, image, strategy)), parent);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void MissingChildWarnsEveryBranchUsingTheSameFile(bool addSecondLater, bool useAlias)
    {
        var root = FixtureNode("changepk.exe");
        var left = FixtureNode("apisetschema.v2.dll", root);
        var right = FixtureNode("apisetschema.v4.dll", root);
        var unrelated = FixtureNode("SystemSettings.exe", root);
        var otherFile = FixtureNode("apisetschema.v6.dll", unrelated, "Shared.dll");
        var first = FixtureNode("DevicePairingFolder.dll", left, "Shared.dll");
        var secondEntry = useAlias
            ? new DisplayModuleInfo(new ModuleData("Alias.dll", first.Module.Data.Image, ModuleSearchStrategy.ApplicationDirectory))
            : first.ListEntry;
        var second = addSecondLater ? null : new ModuleTreeViewItem(secondEntry, right);

        var missing = new ModuleData("Missing.dll", null, ModuleSearchStrategy.NOT_FOUND);
        _ = new ModuleTreeViewItem(new DisplayModuleInfo(missing), first);
        second ??= new ModuleTreeViewItem(secondEntry, right);

        foreach (var node in new[] { first, second, left, right, root })
        {
            Assert.That(node.HasChildErrors, Is.True);
            Assert.That(node.Module.Flags.HasFlag(ModuleFlag.ChildrenError), Is.True);
            Assert.That(node.ListEntry.Flags.HasFlag(ModuleFlag.ChildrenError), Is.True);
            Assert.That(node.Module.HasErrors, Is.False);
        }
        Assert.That(otherFile.HasChildErrors, Is.False);
        Assert.That(unrelated.HasChildErrors, Is.False);
    }

    [Test]
    public void ChildWarningsReachRepeatedNodesInACycle()
    {
        var root = FixtureNode("changepk.exe");
        var first = FixtureNode("apisetschema.v2.dll", root);
        var second = FixtureNode("apisetschema.v4.dll", first);
        var backReference = new ModuleTreeViewItem(first.ListEntry, second);
        Assert.That(backReference.IsCycle, Is.True);
        Assert.That(root.HasChildErrors, Is.False);

        var missing = new ModuleData("Missing.dll", null, ModuleSearchStrategy.NOT_FOUND);
        _ = new ModuleTreeViewItem(new DisplayModuleInfo(missing), second);

        Assert.That(backReference.HasChildErrors, Is.True);
        Assert.That(first.HasChildErrors, Is.True);
        Assert.That(second.HasChildErrors, Is.True);
        Assert.That(root.HasChildErrors, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void MissingImportsAffectOnlyTheRequestingBranchAndTheSharedListEntry(bool missingFirst)
    {
        var root = FixtureNode("changepk.exe");
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), PeReadOptions.Headers);
        var valid = new ModuleData("Shared.dll", image, ModuleSearchStrategy.ApplicationDirectory);
        var missing = new ModuleData("Shared.dll", image, ModuleSearchStrategy.ApplicationDirectory, ModuleFlag.MissingImports);
        var entry = new DisplayModuleInfo(missingFirst ? missing : valid);

        ModuleTreeViewItem AddBranch(string file, ModuleData import)
        {
            var parent = FixtureNode(file, root);
            entry.IncludeImport(import);
            return new ModuleTreeViewItem(entry, parent, import);
        }

        var first = AddBranch("apisetschema.v2.dll", missingFirst ? missing : valid);
        var second = AddBranch("apisetschema.v4.dll", missingFirst ? valid : missing);
        Assert.That(first.Module.HasErrors, Is.EqualTo(missingFirst));
        Assert.That(second.Module.HasErrors, Is.EqualTo(!missingFirst));
        Assert.That(first.ParentModule.HasChildErrors, Is.EqualTo(missingFirst));
        Assert.That(second.ParentModule.HasChildErrors, Is.EqualTo(!missingFirst));
        Assert.That(entry.HasErrors, Is.True);
        Assert.That(ModuleTreeViewItem.FindListEntry([first, second], entry), Is.SameAs(missingFirst ? first : second));

        var requester = (missingFirst ? first : second).ParentModule;
        var otherBranch = FixtureNode("SystemSettings.exe", root);
        var repeatedRequester = new ModuleTreeViewItem(requester.ListEntry, otherBranch);
        Assert.That(repeatedRequester.HasChildErrors, Is.True);
        Assert.That(otherBranch.HasChildErrors, Is.True);

        // Both branches get the child warning, but the missing export still takes priority.
        var child = new ModuleData("Missing.dll", null, ModuleSearchStrategy.NOT_FOUND);
        _ = new ModuleTreeViewItem(new DisplayModuleInfo(child), first);
        Assert.That(first.Module.TreeStatusIcon, Is.EqualTo(missingFirst ? IconKind.Missing : IconKind.Warning));
        Assert.That(second.Module.TreeStatusIcon, Is.EqualTo(missingFirst ? IconKind.Warning : IconKind.Missing));
        Assert.That(entry.StatusIcon, Is.EqualTo(IconKind.Missing));
    }

    [Test]
    public void HighlightFallsBackToTheLoadedBranchUntilTheFailingImporterIsExpanded()
    {
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), PeReadOptions.Headers);
        var valid = new ModuleData("Shared.dll", image, ModuleSearchStrategy.ApplicationDirectory);
        var missing = new ModuleData("Shared.dll", image, ModuleSearchStrategy.ApplicationDirectory, ModuleFlag.MissingImports);
        var entry = new DisplayModuleInfo(valid);
        var loaded = new ModuleTreeViewItem(entry);
        var unrelated = new ModuleTreeViewItem(new DisplayModuleInfo(missing));

        // Selecting another importer in the list updates the shared entry before its tree nodes exist.
        entry.IncludeImport(missing);
        Assert.That(ModuleTreeViewItem.FindListEntry([unrelated], entry), Is.Null);
        Assert.That(ModuleTreeViewItem.FindListEntry([unrelated, loaded], entry), Is.SameAs(loaded));

        var failing = new ModuleTreeViewItem(entry, import: missing);
        Assert.That(ModuleTreeViewItem.FindListEntry([unrelated, loaded, failing], entry), Is.SameAs(failing));
    }
}
