using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace Flow.Launcher.Plugin.ClipboardPlus.Core.Helpers;

/// <summary>Immediate clipboard data transfers, without delayed OLE rendering.</summary>
public static class NativeClipboard
{
    private const uint UnicodeText = 13;
    private const uint Dib = 8;
    private const uint DibV5 = 17;
    private const uint Bitmap = 2;
    private const uint Moveable = 2;
    internal const int CantOpen = unchecked((int)0x800401D0);

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint RegisterClipboardFormat(string format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr memory);

    internal static byte[] EncodeText(string text) => Encoding.Unicode.GetBytes(text + "\0");

    public static void SetText(string text)
    {
        var bytes = EncodeText(text);
        var memory = GlobalAlloc(Moveable, (UIntPtr)bytes.Length);
        if (memory == IntPtr.Zero) throw new Win32Exception();
        IntPtr owner = IntPtr.Zero;
        try
        {
            var pointer = GlobalLock(memory);
            if (pointer == IntPtr.Zero) throw new Win32Exception();
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
            finally { GlobalUnlock(memory); }

            // A real window is required: EmptyClipboard with a NULL owner cannot set data.
            owner = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (owner == IntPtr.Zero) throw new Win32Exception();
            if (!OpenClipboard(owner)) throw new COMException("Clipboard is busy.", CantOpen);
            try
            {
                if (!EmptyClipboard()) throw new Win32Exception();
                if (SetClipboardData(UnicodeText, memory) == IntPtr.Zero) throw new Win32Exception();
                memory = IntPtr.Zero; // Windows owns the allocation after success.
            }
            finally { CloseClipboard(); }
        }
        finally
        {
            if (memory != IntPtr.Zero) GlobalFree(memory);
            if (owner != IntPtr.Zero) DestroyWindow(owner);
        }
    }

    internal static bool HasImage()
    {
        var png = RegisterClipboardFormat("PNG");
        return (png != 0 && IsClipboardFormatAvailable(png)) ||
            IsClipboardFormatAvailable(Dib) || IsClipboardFormatAvailable(DibV5) ||
            IsClipboardFormatAvailable(Bitmap);
    }

    // Copy bytes while open; decode only after releasing the clipboard.
    internal static byte[]? ReadPng()
    {
        var png = RegisterClipboardFormat("PNG");
        if (png == 0 || !IsClipboardFormatAvailable(png)) return null;
        if (!OpenClipboard(IntPtr.Zero)) throw new COMException("Clipboard is busy.", CantOpen);
        try
        {
            var memory = GetClipboardData(png);
            if (memory == IntPtr.Zero) return null;
            var size = GlobalSize(memory).ToUInt64();
            if (size == 0 || size > int.MaxValue) return null;
            var pointer = GlobalLock(memory);
            if (pointer == IntPtr.Zero) return null;
            try
            {
                var bytes = new byte[(int)size];
                Marshal.Copy(pointer, bytes, 0, bytes.Length);
                return bytes;
            }
            finally { GlobalUnlock(memory); }
        }
        finally { CloseClipboard(); }
    }

    internal static BitmapSource DecodePng(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    // A failed read is retried only while the clipboard is still the same generation.
    internal static async Task<T?> ReadWithRetryAsync<T>(Func<Task<T?>> read, Func<uint> sequence,
        uint expectedSequence, int attempts = 5, int delayMs = 40) where T : class
    {
        for (var i = 0; i < attempts; i++)
        {
            if (sequence() != expectedSequence) return null;
            try
            {
                var result = await read();
                if (sequence() != expectedSequence) return null;
                if (result != null) return result;
            }
            catch (COMException e) when (e.HResult == CantOpen) { }
            if (i + 1 < attempts) await Task.Delay(delayMs);
        }
        return null;
    }
}
