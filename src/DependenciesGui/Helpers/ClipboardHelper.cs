using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace Dependencies;

internal static class ClipboardHelper
{
    public static void CopyText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        try
        {
            Clipboard.SetText(text);
        }
        catch (COMException ex)
        {
            // Another application may have the clipboard open.
            Debug.WriteLine(ex);
        }
    }
}
