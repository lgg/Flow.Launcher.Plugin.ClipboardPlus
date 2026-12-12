using System;
using System.ComponentModel;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Media;

namespace Flow.Launcher.Plugin.ClipboardPlus.Core.Helpers;

/// <summary>Immediate clipboard data transfers, without delayed OLE rendering.</summary>
public static class NativeClipboard
{
    private const uint UnicodeText = 13;
    private const uint FileDrop = 15;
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
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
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

    public static void SetText(string text) => SetFormats((UnicodeText, EncodeText(text)));

    public static void Clear() => SetFormats();

    [DllImport("kernel32.dll")] private static extern uint GetACP();

    internal static byte[] EncodeRtf(string rtf) =>
        EncodeRtf(rtf, CodePagesEncodingProvider.Instance.GetEncoding((int)GetACP()) ?? Encoding.Default);

    internal static byte[] EncodeRtf(string rtf, Encoding fallbackEncoding)
    {
        var encoding = ResolveRtfEncoding(rtf, fallbackEncoding);
        var strictEncoding = (Encoding)encoding.Clone();
        strictEncoding.EncoderFallback = EncoderFallback.ExceptionFallback;
        ValidateRtfEncoding(strictEncoding);
        if (rtf.Contains('\0')) throw new FormatException("RTF contains an embedded NUL.");
        return strictEncoding.GetBytes(rtf + "\0");
    }

    private static Encoding ResolveRtfEncoding(string rtf, Encoding fallbackEncoding)
    {
        // Only inspect the initial RTF header, not escaped text or nested destinations.
        var header = Regex.Match(rtf, @"\A\s*\{\\rtf[0-9]+(?:[ \r\n\t]*\\[a-zA-Z]+(?:-?[0-9]+)?[ ]?)*").Value;
        var declared = Regex.Match(header, @"\\ansicpg(?![a-zA-Z])(?<page>-?[0-9]+)?");
        Encoding encoding = fallbackEncoding;
        if (declared.Success)
        {
            if (!int.TryParse(declared.Groups["page"].Value, out var page) || page <= 0)
                throw new FormatException("Invalid RTF code page.");
            encoding = CodePagesEncodingProvider.Instance.GetEncoding(page) ?? Encoding.GetEncoding(page);
        }
        else if (Regex.IsMatch(header, @"\\mac(?![a-zA-Z0-9])"))
            encoding = CodePagesEncodingProvider.Instance.GetEncoding(10000)!;
        else if (Regex.IsMatch(header, @"\\pc(?![a-zA-Z0-9])"))
            encoding = CodePagesEncodingProvider.Instance.GetEncoding(437)!;
        else if (Regex.IsMatch(header, @"\\pca(?![a-zA-Z0-9])"))
            encoding = CodePagesEncodingProvider.Instance.GetEncoding(850)!;

        return encoding;
    }

    private static void ValidateRtfEncoding(Encoding encoding)
    {
        var ascii = new char[128];
        for (int i = 0; i < ascii.Length; i++) ascii[i] = (char)i;
        if (!encoding.GetBytes(ascii).AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(ascii)))
            throw new FormatException("RTF code page is not ASCII-compatible.");
    }

    internal static string? DecodeUnicodeText(byte[]? bytes)
    {
        if (bytes == null || bytes.Length < 2) return null;
        for (int i = 0; i + 1 < bytes.Length; i += 2)
        {
            if (bytes[i] != 0 || bytes[i + 1] != 0) continue;
            try { return new UnicodeEncoding(false, false, true).GetString(bytes, 0, i); }
            catch (DecoderFallbackException) { return null; }
        }
        // CF_UNICODETEXT requires a UTF-16 NUL terminator.
        return null;
    }

    internal static string? DecodeRtf(byte[]? bytes, Encoding fallbackEncoding)
    {
        if (bytes == null) return null;
        var end = Array.IndexOf(bytes, (byte)0);
        if (end <= 0) return null;
        try
        {
            var header = Encoding.Latin1.GetString(bytes, 0, end);
            if (!header.TrimStart().StartsWith(@"{\rtf", StringComparison.Ordinal)) return null;
            var encoding = (Encoding)ResolveRtfEncoding(header, fallbackEncoding).Clone();
            encoding.DecoderFallback = DecoderFallback.ExceptionFallback;
            ValidateRtfEncoding(encoding);
            var text = encoding.GetString(bytes, 0, end);
            // Binary RTF is not a managed string representation. Let the WinRT
            // provider handle it rather than truncating an embedded NUL.
            if (Regex.IsMatch(text, @"\\bin-?[0-9]+") || !text.TrimEnd().EndsWith("}", StringComparison.Ordinal))
                return null;
            return text;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException)
        {
            return null;
        }
    }

    public static void SetRichText(string rtf, string plainText)
    {
        var format = RegisterClipboardFormat("Rich Text Format");
        if (format == 0) throw new Win32Exception();
        // Use the document's declared encoding; the system ANSI page is only a fallback.
        SetFormats((format, EncodeRtf(rtf)), (UnicodeText, EncodeText(plainText)));
    }

    // DROPFILES is a 20-byte structure followed by a double-NUL-terminated UTF-16 list.
    internal static byte[] EncodeFileDrop(string[] paths)
    {
        if (paths.Length == 0) throw new ArgumentException("File list is empty.");
        foreach (var path in paths)
            if (string.IsNullOrEmpty(path) || path.Contains('\0'))
                throw new ArgumentException("Invalid file list.");
        var names = Encoding.Unicode.GetBytes(string.Join("\0", paths) + "\0\0");
        var data = new byte[checked(20 + names.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 20);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 1); // fWide
        names.CopyTo(data, 20);
        return data;
    }

    public static void SetFiles(string[] paths)
    {
        var effect = RegisterClipboardFormat("Preferred DropEffect");
        if (effect == 0) throw new Win32Exception();
        var copyEffect = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(copyEffect, 1); // DROPEFFECT_COPY
        SetFormats((FileDrop, EncodeFileDrop(paths)), (effect, copyEffect));
    }

    public static void SetImage(BitmapSource image)
    {
        var png = RegisterClipboardFormat("PNG");
        if (png == 0) throw new Win32Exception();
        var (pngBytes, dibBytes) = EncodeImage(image);
        SetFormats((png, pngBytes), (Dib, dibBytes));
    }

    internal static (byte[] Png, byte[] Dib) EncodeImage(BitmapSource image)
    {
        var pngEncoder = new PngBitmapEncoder();
        pngEncoder.Frames.Add(BitmapFrame.Create(image));
        using var pngStream = new MemoryStream();
        pngEncoder.Save(pngStream);

        // Provide a conventional DIB as well, for applications which do not accept PNG.
        var bmpEncoder = new BmpBitmapEncoder();
        bmpEncoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(image, PixelFormats.Bgr24, null, 0)));
        using var bmpStream = new MemoryStream();
        bmpEncoder.Save(bmpStream);
        return (pngStream.ToArray(), bmpStream.ToArray()[14..]);
    }

    private static void SetFormats(params (uint Format, byte[] Bytes)[] formats)
    {
        var allocations = new IntPtr[formats.Length];
        IntPtr owner = IntPtr.Zero;
        try
        {
            // Allocate and populate every format before opening the clipboard.
            for (int i = 0; i < formats.Length; i++)
            {
                var bytes = formats[i].Bytes;
                var memory = GlobalAlloc(Moveable, (UIntPtr)bytes.Length);
                if (memory == IntPtr.Zero) throw new Win32Exception();
                allocations[i] = memory;
                var pointer = GlobalLock(memory);
                if (pointer == IntPtr.Zero) throw new Win32Exception();
                try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
                finally { GlobalUnlock(memory); }
            }

            // A real window is required: EmptyClipboard with a NULL owner cannot set data.
            owner = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (owner == IntPtr.Zero) throw new Win32Exception();
            // Retry acquisition only: keep the prepared buffers and owner on this STA thread.
            WriteWithRetry(() => TryOpenForWrite(owner), () =>
            {
                bool transferred = false;
                try
                {
                    if (!EmptyClipboard()) throw new Win32Exception();
                    for (int i = 0; i < formats.Length; i++)
                    {
                        if (SetClipboardData(formats[i].Format, allocations[i]) == IntPtr.Zero)
                            throw new Win32Exception();
                        allocations[i] = IntPtr.Zero; // Windows owns the allocation after success.
                    }
                    transferred = true;
                }
                finally
                {
                    // Once acquired, never repeat EmptyClipboard/SetClipboardData, even if
                    // transfer or close fails: another application may have consumed the data.
                    if (!CloseClipboard() && transferred) throw new Win32Exception();
                }
            });
        }
        finally
        {
            foreach (var memory in allocations)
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

    // A sequence is a change detector, not a copy-operation ID. Only advance it
    // while holding the clipboard, where a delayed renderer can supply data.
    internal sealed class ReadContext
    {
        private readonly Func<uint> _sequence;
        private readonly Func<IntPtr> _owner;
        private IntPtr _expectedOwner;
        private uint _expectedSequence;
        private bool _invalid;

        internal ReadContext(uint sequence, IntPtr owner, Func<uint> currentSequence, Func<IntPtr> currentOwner)
        {
            _expectedSequence = sequence;
            _expectedOwner = owner;
            _sequence = currentSequence;
            _owner = currentOwner;
        }

        internal bool IsCurrent() => !_invalid && _expectedSequence != 0 &&
            _sequence() == _expectedSequence && OwnerMatches(_owner());

        // The owner window can disappear while immediate-rendered data stays in
        // the clipboard (including our own short-lived native writer window).
        private bool OwnerMatches(IntPtr owner) => owner == _expectedOwner ||
            owner == IntPtr.Zero;

        internal bool AdvanceAfterProtectedRead()
        {
            var sequence = _sequence();
            var owner = _owner();
            if (_invalid || sequence == 0 || !OwnerMatches(owner))
            {
                _invalid = true;
                return false;
            }
            _expectedSequence = sequence;
            _expectedOwner = owner;
            return true;
        }
    }

    internal static ReadContext CreateReadContext() =>
        new(GetClipboardSequenceNumber(), GetClipboardOwner(), GetClipboardSequenceNumber, GetClipboardOwner);

    // Copy bytes while open; decode only after releasing the clipboard.
    internal static byte[]? ReadPng(ReadContext? context = null)
    {
        var png = RegisterClipboardFormat("PNG");
        return png == 0 ? null : ReadBytes(png, context);
    }

    internal static byte[]? ReadDib(bool version5, ReadContext? context = null) =>
        ReadBytes(version5 ? DibV5 : Dib, context);

    private static byte[]? ReadBytes(uint format, ReadContext? context)
    {
        if (!IsClipboardFormatAvailable(format)) return null;
        if (!OpenClipboard(IntPtr.Zero)) throw new COMException("Clipboard is busy.", CantOpen);
        try
        {
            if (context != null && !context.IsCurrent()) return null;
            var bytes = CopyGlobalBytes(format);
            if (context != null && !context.AdvanceAfterProtectedRead()) return null;
            return bytes;
        }
        finally { CloseClipboard(); }
    }

    // Only call under OpenClipboard; the caller owns the returned byte array.
    private static byte[]? CopyGlobalBytes(uint format)
    {
        var memory = GetClipboardData(format);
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

    internal sealed record TextSnapshot(string Plain, string Rich)
    {
        internal bool HasContent => Plain.Length != 0 || Rich.Length != 0;
    }

    internal static bool HasNativeText()
    {
        var rtf = RegisterClipboardFormat("Rich Text Format");
        return IsClipboardFormatAvailable(UnicodeText) ||
            (rtf != 0 && IsClipboardFormatAvailable(rtf));
    }

    internal static TextSnapshot? ReadNativeText(ReadContext context)
    {
        var rtf = RegisterClipboardFormat("Rich Text Format");
        if (!OpenClipboard(IntPtr.Zero)) throw new COMException("Clipboard is busy.", CantOpen);
        byte[]? plainBytes = null, richBytes = null;
        try
        {
            if (!context.IsCurrent()) return null;
            if (IsClipboardFormatAvailable(UnicodeText)) plainBytes = CopyGlobalBytes(UnicodeText);
            if (rtf != 0 && IsClipboardFormatAvailable(rtf)) richBytes = CopyGlobalBytes(rtf);
            if (!context.AdvanceAfterProtectedRead()) return null;
        }
        finally { CloseClipboard(); }

        var plain = DecodeUnicodeText(plainBytes) ?? string.Empty;
        var rich = DecodeRtf(richBytes, CodePagesEncodingProvider.Instance.GetEncoding((int)GetACP()) ?? Encoding.Default)
            ?? string.Empty;
        var snapshot = new TextSnapshot(plain, rich);
        return snapshot.HasContent ? snapshot : null;
    }

    // Materialize known formats before using WinRT, without parsing their payloads
    // or holding OpenClipboard across WinRT/OLE calls. WinRT retains its existing
    // conversion semantics (including rich text and virtual storage items).
    internal static bool PrepareTextOrFiles(ReadContext context, bool text, bool rich)
    {
        var rtf = rich ? RegisterClipboardFormat("Rich Text Format") : 0;
        var hasNative = text ? IsClipboardFormatAvailable(UnicodeText) || IsClipboardFormatAvailable(1) ||
            IsClipboardFormatAvailable(7) || (rtf != 0 && IsClipboardFormatAvailable(rtf)) : IsClipboardFormatAvailable(FileDrop);
        if (!hasNative) return context.IsCurrent();
        if (!OpenClipboard(IntPtr.Zero)) throw new COMException("Clipboard is busy.", CantOpen);
        try
        {
            if (!context.IsCurrent()) return false;
            if (text)
            {
                foreach (var format in new uint[] { UnicodeText, 1, 7 })
                {
                    if (!IsClipboardFormatAvailable(format)) continue;
                    if (GetClipboardData(format) != IntPtr.Zero) break;
                }
                if (rich)
                {
                    if (rtf != 0 && IsClipboardFormatAvailable(rtf)) _ = GetClipboardData(rtf);
                }
            }
            else if (IsClipboardFormatAvailable(FileDrop))
                _ = GetClipboardData(FileDrop);
            return context.AdvanceAfterProtectedRead();
        }
        finally { CloseClipboard(); }
    }

    // Wrap standard packed DIBs in a BMP file header. Unsupported layouts fall back to WPF.
    internal static byte[] WrapDib(byte[] dib)
    {
        if (dib.Length < 40) throw new FormatException("Unsupported DIB header.");
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (headerSize != 40 && headerSize != 108 && headerSize != 124)
            throw new FormatException("Unsupported DIB header.");
        if (headerSize > dib.Length) throw new FormatException("Truncated DIB header.");
        var bpp = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14));
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16));
        var colors = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(32));
        if (bpp != 1 && bpp != 4 && bpp != 8 && bpp != 16 && bpp != 24 && bpp != 32)
            throw new FormatException("Unsupported DIB bit depth.");
        if (compression != 0 && compression != 3 && compression != 6)
            throw new FormatException("Unsupported DIB compression.");
        // Embedded color profiles can change the packed pixel offset; let WPF handle them.
        if (headerSize == 124 && BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(112)) != 0)
            throw new FormatException("DIB contains a color profile.");
        if (colors == 0 && bpp <= 8) colors = 1u << bpp;
        uint masks = headerSize == 40 ? compression == 3 ? 12u : compression == 6 ? 16u : 0u : 0u;
        ulong offset = (ulong)headerSize + masks + (ulong)colors * 4;
        if (offset >= (ulong)dib.Length) throw new FormatException("Invalid DIB pixel offset.");
        var bmp = new byte[checked(dib.Length + 14)];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2), (uint)bmp.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10), (uint)(offset + 14));
        dib.CopyTo(bmp, 14);
        return bmp;
    }

    internal static BitmapSource DecodeImage(byte[] bytes)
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

    internal static bool IsBusy(Exception exception) => exception.HResult == CantOpen;

    // OpenClipboard normally reports access denied when another process holds the lock.
    // Preserve the bounded retry for an unspecified error, but report known permanent errors.
    internal static bool IsTransientOpenError(int error) => error is 0 or 5 or 33 or 170;

    private static bool TryOpenForWrite(IntPtr owner)
    {
        if (OpenClipboard(owner)) return true;
        var error = Marshal.GetLastWin32Error();
        if (IsTransientOpenError(error)) return false;
        throw new Win32Exception(error);
    }

    // Called on the dedicated STA worker, not the UI thread. The transfer runs at most once.
    internal static void WriteWithRetry(Func<bool> tryOpen, Action transfer, int attempts = 8, int delayMs = 100)
    {
        if (attempts <= 0) throw new ArgumentOutOfRangeException(nameof(attempts));
        if (delayMs < 0) throw new ArgumentOutOfRangeException(nameof(delayMs));
        for (int i = 0; i < attempts; i++)
        {
            if (tryOpen())
            {
                transfer();
                return;
            }
            if (i + 1 < attempts) Thread.Sleep(delayMs);
        }
        throw new COMException("Clipboard is busy.", CantOpen);
    }

    internal static BitmapSource? TryDecodeImage(byte[] bytes, bool isDib, Action<int>? onError = null)
    {
        try { return DecodeImage(isDib ? WrapDib(bytes) : bytes); }
        catch (Exception e) when (e is NotSupportedException || e is FileFormatException ||
            e is ArgumentException || e is FormatException || e is COMException)
        {
            onError?.Invoke(e.HResult);
            return null;
        }
    }

    internal static BitmapSource? ReadNativeImage(Action<int>? onDecodeError = null, ReadContext? context = null)
    {
        var png = ReadPng(context);
        if (png != null && TryDecodeImage(png, false, onDecodeError) is BitmapSource image)
            return image;
        foreach (var version5 in new[] { true, false })
        {
            if (context != null && !context.IsCurrent()) return null;
            var dib = ReadDib(version5, context);
            if (dib != null && TryDecodeImage(dib, true, onDecodeError) is BitmapSource bitmap)
                return bitmap;
        }
        return null;
    }

    // Only owned native data can survive a sequence change after capture. WinRT
    // and WPF must validate both sides of their independently managed read.
    internal static Task<T?> ReadWithRetryAsync<T>(Func<Task<T?>> read, Func<uint> sequence,
        uint expectedSequence, int attempts = 10, int delayMs = 60) where T : class =>
        ReadCaptureWithRetryAsync(read, () => sequence() == expectedSequence,
            () => true, false, attempts, delayMs);

    internal static async Task<T?> ReadCaptureWithRetryAsync<T>(Func<Task<T?>> read,
        Func<bool> isCurrent, Func<bool> isActive, bool ownsResult = false,
        int attempts = 10, int delayMs = 60, bool retryOnNull = true) where T : class
    {
        if (attempts <= 0) throw new ArgumentOutOfRangeException(nameof(attempts));
        if (delayMs < 0) throw new ArgumentOutOfRangeException(nameof(delayMs));
        for (var i = 0; i < attempts; i++)
        {
            if (!isActive() || !isCurrent()) return null;
            try
            {
                var result = await read();
                if (!isActive()) return null;
                if (result != null && (ownsResult || isCurrent())) return result;
                if (result == null && !retryOnNull) return null;
            }
            catch (Exception e) when (IsBusy(e)) { }
            if (!isActive() || !isCurrent()) return null;
            if (i + 1 < attempts) await Task.Delay(delayMs);
        }
        return null;
    }
}
