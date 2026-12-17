using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NUnit.Framework;

namespace Dependencies.Test;

[TestFixture]
[Apartment(ApartmentState.STA)]
public class GuiTests
{
    [Test]
    public void DisplaysTheDemanglerWithoutChangingTheImportName()
    {
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath("DevicePairingFolder.dll"));
        var imports = image.Imports.SelectMany(dll => dll.ImportList);
        const string decorated = "??1type_info@@UEAA@XZ";
        var symbol = imports.First(import => import.Name == decorated);
        var row = new DisplayPeImport(symbol, symbol.ModuleName, true);
        Assert.That(row.Demangler, Is.EqualTo("LLVM"));
        Assert.That(symbol.Name, Is.EqualTo(decorated));

        var plain = new DisplayPeExport(image.Exports.First(export => export.Name == "DllCanUnloadNow"));
        Assert.That(plain.Demangler, Is.EqualTo("None"));
        Assert.That(plain.Name, Is.EqualTo("DllCanUnloadNow"));
    }

    [Test]
    public void SearchFolderCommandsTrackSelectionAndOrdering()
    {
        var folders = new SearchFolderViewModel("working", ["first"]);
        Assert.That(folders.EditEntryCommand.CanExecute(null), Is.False);
        Assert.That(folders.DeleteEntryCommand.CanExecute(null), Is.False);

        folders.NewEntryCommand.Execute(null);
        folders.SelectedFolder.Folder = "last";
        Assert.That(folders.SelectedFolder.IsEditable, Is.True);
        Assert.That(folders.MoveUpCommand.CanExecute(null), Is.True);
        Assert.That(folders.MoveDownCommand.CanExecute(null), Is.False);

        int changes = 0;
        folders.MoveUpCommand.CanExecuteChanged += (_, _) => ++changes;
        folders.MoveUpCommand.Execute(null);
        Assert.That(changes, Is.Positive);
        Assert.That(folders.SearchFolders.Select(f => f.Folder), Is.EqualTo(new[] { "last", "first" }));
        Assert.That(folders.MoveUpCommand.CanExecute(null), Is.False);
        Assert.That(folders.MoveDownCommand.CanExecute(null), Is.True);

        folders.DeleteEntryCommand.Execute(null);
        Assert.That(folders.SelectedFolder, Is.Null);
        Assert.That(folders.DeleteEntryCommand.CanExecute(null), Is.False);
    }

    [Test]
    public void ListFilterNotifiesAndClearsWithoutDroppingRows()
    {
        var list = new DependencyCustomListView();
        list.Items.Add(new Row("USER32.dll"));
        list.Items.Add(new Row("kernel32.dll"));
        List<string> changes = [];
        list.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        list.FindCommand.Execute(null);
        list.FilterText = "User";
        Assert.That(list.IsSearchVisible, Is.True);
        Assert.That(list.Items.Count, Is.EqualTo(1));
        Assert.That(changes, Does.Contain(nameof(list.FilterText)));

        list.ClearFilterCommand.Execute(null);
        Assert.That(list.IsSearchVisible, Is.False);
        Assert.That(list.Items.Count, Is.EqualTo(2));
    }

    private sealed class Row(string name) : IFilterable
    {
        public string FilterName { get; } = name;
    }
}
