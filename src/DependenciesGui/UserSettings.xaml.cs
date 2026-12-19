using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.Properties;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;

namespace Dependencies;

internal static class NameDictionaryHelper
{
    public static string GetDisplayName(LanguageSpecificStringDictionary nameDictionary)
    {
        // Look up the display name based on the UI culture, which is the same culture
        // used for resource loading.
        var userLanguage = XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag);

        // Look for an exact match.
        if (nameDictionary.TryGetValue(userLanguage, out var name))
        {
            return name;
        }

        // No exact match; return the name for the most closely related language.
        var bestRelatedness = -1;
        var bestName = string.Empty;

        foreach (var pair in nameDictionary)
        {
            var relatedness = GetRelatedness(pair.Key, userLanguage);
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
            var keyCulture = CultureInfo.GetCultureInfoByIetfLanguageTag(keyLang.IetfLanguageTag);
            var userCulture = CultureInfo.GetCultureInfoByIetfLanguageTag(userLang.IetfLanguageTag);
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
        var i = tag.LastIndexOf('-');
        return i > 0 ? tag.Substring(0, i) : tag;
    }

    private static bool IsPrefixOf(string prefix, string tag)
    {
        return prefix.Length < tag.Length &&
            tag[prefix.Length] == '-' &&
            string.CompareOrdinal(prefix, 0, tag, 0, prefix.Length) == 0;
    }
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
    public List<FontChoice> FontChoices { get; } = Fonts.SystemFontFamilies
        .Select(family => new FontChoice(family)).OrderBy(font => font.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    [ObservableProperty]
    private bool recursiveAnalysisByDefault = Settings.Default.RecursiveAnalysisByDefault;

    [ObservableProperty]
    private bool infiniteDepth = Settings.Default.InfiniteDepth;

    [ObservableProperty]
    private int treeDepth = Math.Max(1, Settings.Default.TreeDepth);

    [ObservableProperty]
    private FontChoice selectedFont;

    public UserSettingsViewModel()
    {
        var name = NameDictionaryHelper.GetDisplayName(new FontFamily(Settings.Default.Font).FamilyNames);
        SelectedFont = FontChoices.Find(choice => choice.Name == name);
    }

    public void Save()
    {
        var settings = Settings.Default;
        settings.RecursiveAnalysisByDefault = RecursiveAnalysisByDefault;
        settings.InfiniteDepth = InfiniteDepth;
        if (TreeDepth > 0)
            settings.TreeDepth = TreeDepth;
        if (SelectedFont != null)
            settings.Font = SelectedFont.Name;
    }
}

public sealed partial class UserSettings : Window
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
        if (!Preferences.InfiniteDepth && (Validation.GetHasError(TreeDepthValue) || Preferences.TreeDepth < 1))
        {
            MessageBox.Show(this, "Enter a whole number of at least 1 for the recursive analysis depth.", Title);
            TreeDepthValue.Focus();
            return;
        }

        Preferences.Save();
        Close();
    }

    private void NumericOnly(object sender, TextCompositionEventArgs e) =>
        e.Handled = e.Text.Any(c => c is < '0' or > '9');
}
