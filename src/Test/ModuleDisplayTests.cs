using NUnit.Framework;
using System.ComponentModel;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Windows.Controls;

namespace Dependencies.Test;

[TestFixture]
public sealed class ModuleDisplayTests : ModuleTestFixture
{
    [TestCase("Example.exe", Machine.I386, "x86", "i386", "Executable")]
    [TestCase("Example.dll", Machine.Amd64, "amd64", "AMD64", "Dll; Executable")]
    [TestCase("Example.dll", Machine.Arm64, "arm64", "ARM64", "Dll; Executable")]
    public void DistinguishesProcessorNamesFromDisplayLabels(string file, Machine machine, string processor, string cpu, string type)
    {
        var image = PeSnapshot.Read(WriteModule(file, machine), PeReadOptions.Headers);
        var module = new DisplayModuleInfo(new Dependency(file, ModuleResolution.Resolved(image, ModuleSearchStrategy.ROOT)));
        Assert.That(image.Processor, Is.EqualTo(processor));
        Assert.That(module.Cpu, Is.EqualTo(cpu));
        Assert.That(module.Type, Is.EqualTo(type));
    }

    [Test]
    public void UnresolvedForwarderDoesNotFlagItsParentOrHideARequiredReference()
    {
        const string name = "System.Data.Odbc";
        var image = PeSnapshot.Read(typeof(object).Assembly.Location, PeReadOptions.Headers);
        var parent = new ModuleTreeNode(new DisplayModuleInfo(new Dependency("Root", ModuleResolution.Resolved(image, ModuleSearchStrategy.ROOT))));
        var forwarder = new Dependency(name, ModuleResolution.Unresolved(ResolutionStatus.UnresolvedTypeForwarder), isAssemblyReference: true);
        var child = new ModuleTreeNode(new DisplayModuleInfo(forwarder), parent);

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
        var rows = DependencyImportList.ImportRows(result).ToArray();
        Assert.That(rows, Has.Length.EqualTo(descriptors.Sum(dll => dll.ImportList.Count)));
        Assert.That(rows.Select(row => row.StatusIcon), Is.All.EqualTo(IconKind.DelayLoad));
        Assert.That(rows.First().ModuleLabel, Does.Contain("optional"));
    }

    [Test]
    public void OnlyTheSelectedImportEdgePutsMissingSymbolsFirst()
    {
        // Use the fixture's own exports as a stand-in for OLEAUT32: only ordinal 2 matches.
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), PeReadOptions.Imports | PeReadOptions.Exports);
        var descriptor = image.Imports.Single(dll => dll.Name == "OLEAUT32.dll");
        var module = new Dependency(descriptor.Name, ModuleResolution.Resolved(image, ModuleSearchStrategy.ApplicationDirectory));
        var result = new DependencyResult(image);
        result.AddNativeImport(module, [descriptor]);

        var root = DependencyImportList.ImportRows(result);
        var branch = DependencyImportList.ImportRows(result, module);
        Assert.That(root.Select(row => row.Ordinal), Is.EqualTo(new ushort?[] { 8, 25, 9, 2, 277, 6 }));
        Assert.That(branch.Select(row => row.Ordinal), Is.EqualTo(new ushort?[] { 8, 25, 9, 277, 6, 2 }));
    }

    [Test]
    public void ChecksumTextDistinguishesUnverifiedAndMissingImages()
    {
        var path = TestEnvironment.TestDataPath("DevicePairingFolder.dll");
        DisplayModuleInfo Read(PeReadOptions options) => new(new Dependency("Module",
            ModuleResolution.Resolved(PeSnapshot.Read(path, options), ModuleSearchStrategy.ROOT)));

        var verified = Read(PeReadOptions.VerifyChecksum);
        var unverified = Read(PeReadOptions.Headers);
        var missing = new DisplayModuleInfo(new Dependency("Missing.dll", ModuleResolution.Unresolved(ResolutionStatus.Missing)));

        Assert.That(verified.ChecksumText, Is.EqualTo($"0x{verified.Checksum:x08} (correct)"));
        Assert.That(unverified.ChecksumText, Is.EqualTo($"0x{verified.Checksum:x08}"));
        Assert.That(missing.ChecksumText, Is.EqualTo("N/A"));
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void ReplacingSortedSymbolsReappliesTheActiveFilter()
    {
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), PeReadOptions.Exports);
        var list = new DependencyGrid();
        var column = new DataGridTextColumn { SortMemberPath = nameof(DisplaySymbol.Name) };
        list.Columns.Add(column);
        var rows = image.Exports.Select(export => new DisplayPeExport(export)).ToArray();
        list.ReplaceItems(rows);
        column.SortDirection = ListSortDirection.Ascending;
        list.Items.SortDescriptions.Add(new SortDescription(column.SortMemberPath, ListSortDirection.Ascending));
        list.FilterText = "DllGetClassObject";
        Assert.That(list.Items, Has.Count.EqualTo(1));

        list.ReplaceItems(rows.Reverse());
        Assert.That(list.Items.SortDescriptions, Is.Empty);
        Assert.That(column.SortDirection, Is.Null);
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
        var path = WriteModule("Arm64.dll", Machine.Arm64, "kernel32.dll", contract);
        var analysis = DependencyGraph.Open(path);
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

    [TestCase(ResolutionStatus.Missing, "missing, delay-loaded", "is delay-loaded")]
    [TestCase(ResolutionStatus.ArchitectureMismatch, "architecture mismatch", "architecture mismatch")]
    public void RequiredImportsTakePrecedenceOnlyInTheList(ResolutionStatus status, string reason, string tooltip)
    {
        var delayed = new Dependency("Shared.dll", ModuleResolution.Unresolved(status), ModuleFlag.DelayLoad);
        var required = new Dependency("Shared.dll", ModuleResolution.Unresolved(status));
        var entry = new DisplayModuleInfo(delayed);
        var first = new ModuleTreeNode(entry, import: delayed);
        entry.IncludeImport(required);
        Assert.That(entry.HasErrors, Is.True);
        Assert.That(entry.Flags.HasFlag(ModuleFlag.DelayLoad), Is.False);
        var second = new ModuleTreeNode(entry, import: required);

        Assert.That(first.Module.ModuleLabel, Is.EqualTo($"Shared.dll ({reason})"));
        Assert.That(first.Module.Status, Does.Contain(tooltip));
        Assert.That(first.Module.StatusIcon, Is.EqualTo(IconKind.Missing));
        Assert.That(first.Module.AdditionalStatusIcon, Is.EqualTo(IconKind.DelayLoad));
        Assert.That(entry.AdditionalStatusIcon, Is.Null);
        Assert.That(first.Module.HasErrors, Is.False);
        Assert.That(second.Module.HasErrors, Is.True);
        Assert.That(ModuleTreeNode.FindListEntry([first, second], entry), Is.SameAs(second));
    }

    private static ModuleTreeNode FixtureNode(string file, ModuleTreeNode parent = null, string name = null)
    {
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath(file), PeReadOptions.Headers);
        var strategy = parent == null ? ModuleSearchStrategy.ROOT : ModuleSearchStrategy.ApplicationDirectory;
        return new ModuleTreeNode(new DisplayModuleInfo(new Dependency(name ?? file, ModuleResolution.Resolved(image, strategy))), parent);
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
        var second = addSecondLater ? null : new ModuleTreeNode(secondEntry, right);

        var missing = new Dependency("Missing.dll", ModuleResolution.Unresolved(ResolutionStatus.Missing));
        _ = new ModuleTreeNode(new DisplayModuleInfo(missing), first);
        second ??= new ModuleTreeNode(secondEntry, right);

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
        var backReference = new ModuleTreeNode(first.ListEntry, second);
        Assert.That(backReference.IsCycle, Is.True);
        Assert.That(root.HasChildErrors, Is.False);

        var missing = new Dependency("Missing.dll", ModuleResolution.Unresolved(ResolutionStatus.Missing));
        _ = new ModuleTreeNode(new DisplayModuleInfo(missing), second);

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

        ModuleTreeNode AddBranch(string file, Dependency import)
        {
            var parent = FixtureNode(file, root);
            entry.IncludeImport(import);
            return new ModuleTreeNode(entry, parent, import);
        }

        var first = AddBranch("apisetschema.v2.dll", missingFirst ? missing : valid);
        var second = AddBranch("apisetschema.v4.dll", missingFirst ? valid : missing);
        Assert.That(first.Module.HasErrors, Is.EqualTo(missingFirst));
        Assert.That(second.Module.HasErrors, Is.EqualTo(!missingFirst));
        Assert.That(first.ParentModule.HasChildErrors, Is.EqualTo(missingFirst));
        Assert.That(second.ParentModule.HasChildErrors, Is.EqualTo(!missingFirst));
        Assert.That(entry.HasErrors, Is.True);
        Assert.That(ModuleTreeNode.FindListEntry([first, second], entry), Is.SameAs(missingFirst ? first : second));

        var requester = (missingFirst ? first : second).ParentModule;
        var otherBranch = FixtureNode("SystemSettings.exe", root);
        var repeatedRequester = new ModuleTreeNode(requester.ListEntry, otherBranch);
        Assert.That(repeatedRequester.HasChildErrors, Is.True);
        Assert.That(otherBranch.HasChildErrors, Is.True);

        // Both branches get the child warning, but the missing export still takes priority.
        var child = new Dependency("Missing.dll", ModuleResolution.Unresolved(ResolutionStatus.Missing));
        _ = new ModuleTreeNode(new DisplayModuleInfo(child), first);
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
        var repeated = new ModuleTreeNode(first.ListEntry, right);
        var cycle = new ModuleTreeNode(right.ListEntry, repeated);

        Assert.That(first.IsCycle, Is.False);
        Assert.That(repeated.IsCycle, Is.False);
        Assert.That(cycle.IsCycle, Is.True);
    }
}
