using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;

namespace Dependencies;

internal static class ShellIcon
{
    private const uint SHGFI_ICON = 0x100;
    private const uint SHGFI_SMALLICON = 0x1;

    private static readonly BitmapSource Unknown = LoadImage("Question");
    public static readonly BitmapSource Invalid = LoadImage("InvalidOverlay");
    public static readonly BitmapSource DelayLoad = LoadImage("HourglassOverlay");
    public static readonly BitmapSource ClrReference = LoadImage("ReferenceOverlay");

    private static BitmapImage LoadImage(string name)
    {
        var image = new BitmapImage(new Uri($"pack://application:,,,/DependenciesGui;component/Images/{name}.png"));
        image.Freeze();
        return image;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }

    private static class NativeMethods
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr SHGetFileInfo(string path, uint attributes, out ShellFileInfo info, int size, uint flags);

        [DllImport("user32.dll")]
        internal static extern bool DestroyIcon(IntPtr icon);
    }

    private sealed class IconHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public IconHandle(IntPtr value) : base(ownsHandle: true) => SetHandle(value);
        protected override bool ReleaseHandle() => NativeMethods.DestroyIcon(handle);
    }

    public static BitmapSource GetSmallIcon(string path)
    {
        if (!File.Exists(path) || NativeMethods.SHGetFileInfo(path, 0, out var info, Marshal.SizeOf<ShellFileInfo>(),
            SHGFI_ICON | SHGFI_SMALLICON) == IntPtr.Zero)
            return Unknown;

        using var icon = new IconHandle(info.Icon);
        return Imaging.CreateBitmapSourceFromHIcon(icon.DangerousGetHandle(), Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
    }
}
