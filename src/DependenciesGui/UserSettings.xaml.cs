using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.Properties;
using Microsoft.Win32;

namespace Dependencies;

internal static class NameDictionaryHelper
{
    public static string GetDisplayName(LanguageSpecificStringDictionary nameDictionary)
    {
        // Look up the display name based on the UI culture, which is the same culture
        // used for resource loading.
        XmlLanguage userLanguage = XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag);

        // Look for an exact match.
        if (nameDictionary.TryGetValue(userLanguage, out var name))
        {
            return name;
        }

        // No exact match; return the name for the most closely related language.
        int bestRelatedness = -1;
        string bestName = string.Empty;

        foreach (KeyValuePair<XmlLanguage, string> pair in nameDictionary)
        {
            int relatedness = GetRelatedness(pair.Key, userLanguage);
            if (relatedness > bestRelatedness)
            {
                bestRelatedness = relatedness;
                bestName = pair.Value;
            }
        }

        return bestName;
    }

    private static int GetRelatedness(XmlLanguage keyLang, XmlLanguage userLang)
    {
        try
        {
            // Get equivalent cultures.
            CultureInfo keyCulture = CultureInfo.GetCultureInfoByIetfLanguageTag(keyLang.IetfLanguageTag);
            CultureInfo userCulture = CultureInfo.GetCultureInfoByIetfLanguageTag(userLang.IetfLanguageTag);
            if (!userCulture.IsNeutralCulture)
            {
                userCulture = userCulture.Parent;
            }

            // If the key is a prefix or parent of the user language it's a good match.
            if (IsPrefixOf(keyLang.IetfLanguageTag, userLang.IetfLanguageTag) || userCulture.Equals(keyCulture))
            {
                return 2;
            }

            // If the key and user language share a common prefix or parent neutral culture, it's a reasonable match.
            if (IsPrefixOf(TrimSuffix(userLang.IetfLanguageTag), keyLang.IetfLanguageTag) || userCulture.Equals(keyCulture.Parent))
            {
                return 1;
            }
        }
        catch (ArgumentException)
        {
            // Language tag with no corresponding CultureInfo.
        }

        // They're unrelated languages.
        return 0;
    }

    private static string TrimSuffix(string tag)
    {
        int i = tag.LastIndexOf('-');
        return i > 0 ? tag.Substring(0, i) : tag;
    }

    private static bool IsPrefixOf(string prefix, string tag)
    {
        return prefix.Length < tag.Length &&
            tag[prefix.Length] == '-' &&
            string.CompareOrdinal(prefix, 0, tag, 0, prefix.Length) == 0;
    }
}

public enum TreeBuildMode
{
    ChildOnly,
    RecursiveOnlyOnDirectImports,
    Recursive
}

public sealed class FontChoice(FontFamily family)
{
    public string Name { get; } = NameDictionaryHelper.GetDisplayName(family.FamilyNames);

    // Keep symbol font names legible in the preview.
    public FontFamily Preview { get; } = family.GetTypefaces().Any(t => t.TryGetGlyphTypeface(out var face) && face.Symbol)
        ? SystemFonts.MessageFontFamily : family;
}

public sealed partial class UserSettingsViewModel : ObservableObject
{
    public TreeBuildMode[] TreeModes { get; } = (TreeBuildMode[])Enum.GetValues(typeof(TreeBuildMode));
    public List<FontChoice> FontChoices { get; } = Fonts.SystemFontFamilies
        .Select(family => new FontChoice(family)).OrderBy(font => font.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    [ObservableProperty]
    private string peViewerPath = Settings.Default.PeViewerPath;

    [ObservableProperty]
    private bool useCache = Settings.Default.BinaryCacheOptionValue;

    [ObservableProperty]
    private int treeDepth = Settings.Default.TreeDepth;

    [ObservableProperty]
    private TreeBuildMode treeMode;

    [ObservableProperty]
    private FontChoice selectedFont;

    public UserSettingsViewModel()
    {
        if (Enum.TryParse<TreeBuildMode>(Settings.Default.TreeBuildBehaviour, out var mode))
            TreeMode = mode;
        string name = NameDictionaryHelper.GetDisplayName(new FontFamily(Settings.Default.Font).FamilyNames);
        SelectedFont = FontChoices.Find(choice => choice.Name == name);
    }

    [RelayCommand]
    private void Browse()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Executables and DLLs|*.exe;*.dll|All files|*.*",
            InitialDirectory = Path.GetDirectoryName(PeViewerPath)
        };
        if (dialog.ShowDialog() == true)
            PeViewerPath = dialog.FileName;
    }

    public void Save()
    {
        var settings = Settings.Default;
        settings.PeViewerPath = PeViewerPath;
        settings.TreeDepth = TreeDepth;
        settings.TreeBuildBehaviour = TreeMode.ToString();
        settings.BinaryCacheOptionValue = UseCache;
        if (SelectedFont != null)
            settings.Font = SelectedFont.Name;
    }
}

public partial class UserSettings : Window
{
    public UserSettingsViewModel Preferences { get; } = new();

    public UserSettings()
    {
        InitializeComponent();
        DataContext = this;
        if (Preferences.SelectedFont != null)
            FontFamilyList.ScrollIntoView(Preferences.SelectedFont);
    }

    [RelayCommand]
    private void Cancel() => Close();

    [RelayCommand]
    private void Save()
    {
        if (Preferences.UseCache != Settings.Default.BinaryCacheOptionValue)
            MessageBox.Show(this, "Restart Dependencies to apply the new binary caching preference.");
        Preferences.Save();
        Close();
    }

    private void NumericOnly(object sender, TextCompositionEventArgs e) =>
        e.Handled = e.Text.Any(c => c is < '0' or > '9');
}
