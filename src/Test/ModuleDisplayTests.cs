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
        var parent = new ModuleTreeViewItem(new DisplayModuleInfo(new Dependency("Root", ModuleResolution.Resolved(image, ModuleSearchStrategy.ROOT))));
        var forwarder = new Dependency(name, ModuleResolution.Unresolved(ResolutionStatus.UnresolvedTypeForwarder), isAssemblyReference: true);
        var child = new ModuleTreeViewItem(new DisplayModuleInfo(forwarder), parent);

        Assert.That(child.Module.ModuleLabel, Is.EqualTo($"{name} (forwarded types only)"));
        Assert.That(child.Module.StatusIcon, Is.EqualTo(IconKind.Forwarded));
        Assert.That(child.Module.Status, Does.Contain("could not be resolved"));
        Assert.That(child.Module.HasErrors, Is.False);
        Assert.That(parent.HasChildErrors, Is.False);

        var required = new Dependency(name, ModuleResolution.Unresolved(ResolutionStatus.Missing), isAssemblyReference: true);
        Assert.That(required.Key, Is.Not.EqualTo(forwarder.Key));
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
        var module = new Dependency(descriptor.Name, ModuleResolution.Unresolved(ResolutionStatus.ApiSetWithoutHost), ModuleFlag.DelayLoad);
        var descriptors = image.Imports.Where(dll => dll.Name.Equals(descriptor.Name, StringComparison.OrdinalIgnoreCase));
        result.AddNativeImport(module, descriptors);
        Assert.That(result.Imports, Is.Empty);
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
            var analysis = DependencyGraph.Open(path, [], directory);
            var result = analysis.GetDependencies(analysis.Root.Image);
            Assert.That(result.Error, Is.Null);
            foreach (var name in new[] { "kernel32.dll", contract })
            {
                var module = new DisplayModuleInfo(result.Imports.Single(import => import.Name == name));
                Assert.That(module.Data.Resolution.Status, Is.EqualTo(ResolutionStatus.ArchitectureMismatch));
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

    [TestCase(ResolutionStatus.ArchitectureMismatch, " (architecture mismatch)")]
    [TestCase(ResolutionStatus.Missing, "")]
    public void ImportRowsDistinguishArchitectureMismatchesWithoutChangingTheModuleName(ResolutionStatus status, string suffix)
    {
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath("changepk.exe"), PeReadOptions.Imports);
        var import = image.Imports.First(dll => !dll.IsDelayLoad()).ImportList.First();
        var module = new Dependency(import.ModuleName, ModuleResolution.Unresolved(status));
        var row = new DisplayPeImport(import, module, found: false);

        Assert.That(row.ModuleLabel, Is.EqualTo(import.ModuleName + suffix));
        Assert.That(row.ModuleName, Is.EqualTo(import.ModuleName));
    }

    [TestCase(ResolutionStatus.Missing)]
    [TestCase(ResolutionStatus.ArchitectureMismatch)]
    public void FailedApiSetImportsKeepDistinctHostsInTheModuleList(ResolutionStatus status)
    {
        const string contract = "api-ms-win-core-io-l1-1-0.dll";
        var direct = new Dependency(contract, ModuleResolution.Unresolved(status, "kernelbase.dll"));
        var child = new Dependency(contract, ModuleResolution.Unresolved(status, "kernel32.dll"));
        var repeated = new Dependency(contract.ToUpperInvariant(), ModuleResolution.Unresolved(status, "KERNEL32.DLL"), ModuleFlag.DelayLoad);

        Assert.That(direct.Key, Is.Not.EqualTo(child.Key));
        Assert.That(repeated.Key, Is.EqualTo(child.Key));
    }

    [TestCase(ResolutionStatus.Missing, "missing, delay-loaded")]
    [TestCase(ResolutionStatus.ArchitectureMismatch, "architecture mismatch")]
    public void RequiredImportsTakePrecedenceOnlyInTheList(ResolutionStatus status, string reason)
    {
        var delayed = new Dependency("Shared.dll", ModuleResolution.Unresolved(status), ModuleFlag.DelayLoad);
        var required = new Dependency("Shared.dll", ModuleResolution.Unresolved(status));
        var entry = new DisplayModuleInfo(delayed);
        var first = new ModuleTreeViewItem(entry, import: delayed);
        entry.IncludeImport(required);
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
        return new ModuleTreeViewItem(new DisplayModuleInfo(new Dependency(name ?? file, ModuleResolution.Resolved(image, strategy))), parent);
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
            ? new DisplayModuleInfo(new Dependency("Alias.dll", ModuleResolution.Resolved(first.Module.Data.Image, ModuleSearchStrategy.ApplicationDirectory)))
            : first.ListEntry;
        var second = addSecondLater ? null : new ModuleTreeViewItem(secondEntry, right);

        var missing = new Dependency("Missing.dll", ModuleResolution.Unresolved(ResolutionStatus.Missing));
        _ = new ModuleTreeViewItem(new DisplayModuleInfo(missing), first);
        second ??= new ModuleTreeViewItem(secondEntry, right);

        foreach (var node in new[] { first, second, left, right, root })
        {
            Assert.That(node.HasChildErrors, Is.True);
            Assert.That(node.Module.HasChildErrors, Is.True);
            Assert.That(node.ListEntry.HasChildErrors, Is.True);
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

        var missing = new Dependency("Missing.dll", ModuleResolution.Unresolved(ResolutionStatus.Missing));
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
        var valid = new Dependency("Shared.dll", ModuleResolution.Resolved(image, ModuleSearchStrategy.ApplicationDirectory));
        var missing = new Dependency("Shared.dll", ModuleResolution.Resolved(image, ModuleSearchStrategy.ApplicationDirectory), ModuleFlag.MissingImports);
        var entry = new DisplayModuleInfo(missingFirst ? missing : valid);

        ModuleTreeViewItem AddBranch(string file, Dependency import)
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
        var child = new Dependency("Missing.dll", ModuleResolution.Unresolved(ResolutionStatus.Missing));
        _ = new ModuleTreeViewItem(new DisplayModuleInfo(child), first);
        Assert.That(first.Module.TreeStatusIcon, Is.EqualTo(missingFirst ? IconKind.Missing : IconKind.Warning));
        Assert.That(second.Module.TreeStatusIcon, Is.EqualTo(missingFirst ? IconKind.Warning : IconKind.Missing));
        Assert.That(entry.StatusIcon, Is.EqualTo(IconKind.Missing));
    }

    [Test]
    public void OnlyAnAncestorOnTheSameBranchFormsACycle()
    {
        var root = FixtureNode("changepk.exe");
        var left = FixtureNode("apisetschema.v2.dll", root);
        var right = FixtureNode("apisetschema.v4.dll", root);
        var first = FixtureNode("DevicePairingFolder.dll", left);
        var repeated = new ModuleTreeViewItem(first.ListEntry, right);
        var cycle = new ModuleTreeViewItem(right.ListEntry, repeated);

        Assert.That(first.IsCycle, Is.False);
        Assert.That(repeated.IsCycle, Is.False);
        Assert.That(cycle.IsCycle, Is.True);
    }
}
