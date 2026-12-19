using Dependencies.ClrPh;
using Dependencies.Properties;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Shell;

namespace Dependencies;

public sealed partial class App : Application
{
    private async void App_Startup(object sender, StartupEventArgs e)
    {
        Phlib.InitializePhLib();
        SetDropDownMenuToBeRightAligned();

        var window = new MainWindow { IsMaster = true };
        window.Show();
        if (e.Args.Length > 0)
            await window.OpenNewDependencyWindowAsync(e.Args[0]);
    }

    private void App_Exit(object sender, ExitEventArgs e)
    {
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

    public static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    public static void AddToRecentDocuments(string filename)
    {
        var item = new JumpTask
        {
            Title = Path.GetFileName(filename),
            Description = filename,
            ApplicationPath = Environment.ProcessPath,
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
