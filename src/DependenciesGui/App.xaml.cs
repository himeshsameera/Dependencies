using System;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Shell;
using Dependencies.ClrPh;
using Dependencies.Properties;

namespace Dependencies;

public partial class App : Application
{
    internal static BinaryCache Cache { get; private set; }
    internal static PhSymbolProvider Symbols { get; private set; }

    private void App_Startup(object sender, StartupEventArgs e)
    {
        Phlib.InitializePhLib();
        Cache = BinaryCache.Create(Settings.Default.BinaryCacheOptionValue);
        if (Cache is BinaryCacheImpl diskCache)
            diskCache.PreloadKnownDlls();
        Symbols = new PhSymbolProvider();
        SetDropDownMenuToBeRightAligned();

        var window = new MainWindow { IsMaster = true };
        window.Show();
        if (e.Args.Length > 0)
            window.OpenNewDependencyWindow(e.Args[0]);
    }

    private void App_Exit(object sender, ExitEventArgs e)
    {
        Symbols?.Dispose();
        Cache?.Dispose();
        Settings.Default.Save();
    }

    private static void SetDropDownMenuToBeRightAligned()
    {
        var menuDropAlignmentField = typeof(SystemParameters).GetField("_menuDropAlignment", BindingFlags.NonPublic | BindingFlags.Static);
        Action setAlignmentValue = () =>
        {
            if (SystemParameters.MenuDropAlignment && menuDropAlignmentField != null) menuDropAlignmentField.SetValue(null, false);
        };

        setAlignmentValue();

        SystemParameters.StaticPropertyChanged += (sender, e) =>
        {
            setAlignmentValue();
        };
    }

    public static void AddToRecentDocuments(string filename)
    {
        var item = new JumpTask
        {
            Title = Path.GetFileName(filename),
            Description = filename,
            ApplicationPath = Assembly.GetExecutingAssembly().Location,
            Arguments = $"\"{filename}\"",
            CustomCategory = "Tasks"
        };
        var recent = JumpList.GetJumpList(Current);
        recent.JumpItems.Add(item);
        JumpList.AddToRecentCategory(item);
        recent.Apply();

        var files = Settings.Default.RecentFiles;
        files.Remove(filename);
        files.Insert(0, filename);
        while (files.Count > 10)
            files.RemoveAt(files.Count - 1);
    }
}
