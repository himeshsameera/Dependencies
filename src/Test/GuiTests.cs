using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NUnit.Framework;

namespace Dependencies.Test;

[TestFixture]
[Apartment(ApartmentState.STA)]
public class GuiTests
{
    private static ResourceDictionary LoadIcons() => (ResourceDictionary)Application.LoadComponent(
        new Uri("/DependenciesGui;component/Icons.xaml", UriKind.Relative));

    [Test]
    public void WindowAndHeaderIconsLoadFromXaml()
    {
        var resources = LoadIcons();
        foreach (string key in new[] { "ApplicationIcon", "TreeViewIcon", "SortAscendingIcon", "SortDescendingIcon" })
            Assert.That(resources[key], Is.TypeOf<DrawingImage>(), key);
    }

    [Test]
    public void MissingImportsKeepTheirSymbolIconAndChangeTheirStatus()
    {
        var template = (DataTemplate)LoadIcons()["IconWithStatus"];
        (ImageSource Icon, ImageSource StatusIcon) Render(DisplayPeImport row)
        {
            var presenter = new ContentPresenter { ContentTemplate = template, Content = row };
            presenter.Measure(new Size(32, 16));
            return (((Image)template.FindName("Icon", presenter)).Source,
                    ((Image)template.FindName("StatusIcon", presenter)).Source);
        }

        var image = PeSnapshot.Read(TestEnvironment.TestDataPath("DevicePairingFolder.dll"));
        var imports = image.Imports.SelectMany(dll => dll.ImportList).ToList();
        var symbols = new[]
        {
            imports.First(i => !i.ImportByOrdinal && !i.Name.StartsWith('?')),
            imports.First(i => i.Name.StartsWith('?')),
            imports.First(i => i.ImportByOrdinal)
        };

        var icons = new List<ImageSource>();
        foreach (var symbol in symbols)
        {
            var found = Render(new DisplayPeImport(symbol, null, true));
            var missing = Render(new DisplayPeImport(symbol, null, false));
            Assert.That(found.Icon, Is.TypeOf<DrawingImage>());
            Assert.That(found.Icon.IsFrozen, Is.True);
            Assert.That(found.StatusIcon, Is.TypeOf<DrawingImage>());
            Assert.That(missing.StatusIcon, Is.TypeOf<DrawingImage>());
            Assert.That(missing.Icon, Is.SameAs(found.Icon));
            Assert.That(missing.StatusIcon, Is.Not.SameAs(found.StatusIcon));
            icons.Add(found.Icon);
        }
        Assert.That(icons, Is.Unique);
    }

    [Test]
    public void CopiedSymbolRowsEndWithDelayStatusOrVirtualAddress()
    {
        var image = PeSnapshot.Read(TestEnvironment.TestDataPath("DevicePairingFolder.dll"));
        var imports = image.Imports.SelectMany(dll => dll.ImportList);
        const string decorated = "??1type_info@@UEAA@XZ";
        var symbol = imports.First(import => import.Name == decorated);
        var row = new DisplayPeImport(symbol, symbol.ModuleName, true);
        Assert.That(row.Name, Does.Contain("type_info::~type_info"));
        Assert.That(row.ToString(), Does.EndWith($", {row.Name}, {symbol.ModuleName}, {symbol.DelayImport}"));
        Assert.That(symbol.Name, Is.EqualTo(decorated));

        var plain = new DisplayPeExport(image.Exports.First(export => export.Name == "DllCanUnloadNow"));
        Assert.That(plain.Name, Is.EqualTo("DllCanUnloadNow"));
        Assert.That(plain.ToString(), Does.EndWith($", {plain.Name}, {plain.VirtualAddress}"));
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
