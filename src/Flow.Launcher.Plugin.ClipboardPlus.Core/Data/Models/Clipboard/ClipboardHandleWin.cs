// Copyright (c) 2025 Jack251970
// Licensed under the Apache License. See the LICENSE.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;
using Flow.Launcher.Plugin.ClipboardPlus.Core.Utils;

namespace Flow.Launcher.Plugin.ClipboardPlus.Core.Data.Models;

/// <summary>
/// ClipboardHandleWin is a class that handles the clipboard
/// https://learn.microsoft.com/en-us/uwp/api/clipboard
/// </summary>
[SupportedOSPlatform("windows10.0.10240.0")]
internal class ClipboardHandleWin : BaseClipboardHandle, IDisposable
{
    #region Fields

    private static string ClassName => nameof(ClipboardHandleWin);

    private PluginInitContext? _context;
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private readonly object _sourceGate = new();

    #endregion

    #region Properties

    /// <summary>Whether monitoring is active; stopping must invalidate pending reads.</summary>
    [Browsable(false)]
    internal bool Ready { get; set; }

    // instant in monitor
    internal ClipboardMonitorWin ClipboardMonitorInstance { get; set; } = null!;

    #endregion

    #region Methods

    #region Initialization

    public void SetContext(PluginInitContext context)
    {
        _context = context;
    }

    #endregion

    #region Clipboard Management

    /// <summary>
    /// Starts monitoring the system clipboard.
    /// </summary>
    public void StartMonitoring()
    {
        Ready = true;
        Clipboard.ContentChanged += OnClipboardChanged;
    }

    /// <summary>
    /// Stops monitoring the system clipboard.
    /// </summary>
    public void StopMonitoring()
    {
        Ready = false;
        Clipboard.ContentChanged -= OnClipboardChanged;
        _context?.LogDebug(ClassName, "Clipboard content changed listener removed.");
    }

    /// <summary>
    /// Handles the clipboard data change event.
    /// </summary>
    private async void OnClipboardChanged(object? sender, object _)
    {
        var monitor = ClipboardMonitorInstance;
        if (monitor == null || !monitor.TryGetGeneration(out var generation)) return;

        // Snapshot event metadata before the first await. Revalidate under
        // OpenClipboard before reading any native representation.
        var readContext = NativeClipboard.CreateReadContext();
        bool Active() => monitor.IsGenerationCurrent(generation);
        bool Current() => readContext.IsCurrent();
        var entered = false;
        try
        {
            if (!Active() || !Current()) return;
            SourceApplication source;
            lock (_sourceGate)
            {
                if (GetApplicationInfo() && monitor.IsPathExcluded(_executablePath)) return;
                source = new SourceApplication(_executableHandle, _executableName, _executableTitle, _executablePath);
            }

            await _captureGate.WaitAsync();
            entered = true;
            if (!Active() || !Current()) return;
            var formats = monitor.ObservableFormats;
            var hasNativeImage = formats.Images && NativeClipboard.HasImage();

            Task<T?> Read<T>(Func<Task<T?>> read, bool owned = false, bool retryOnNull = true) where T : class =>
                NativeClipboard.ReadCaptureWithRetryAsync(read, Current, Active, owned, retryOnNull: retryOnNull);

            async Task<DataPackageView?> GetView() =>
                await Read(() => Task.FromResult<DataPackageView?>(Clipboard.GetContent()));

            var hasNativeText = formats.Texts && NativeClipboard.HasNativeText();
            var dataObj = hasNativeImage || hasNativeText ? null : await GetView();
            if (formats.Images && (hasNativeImage || (dataObj != null && IsDataImage(dataObj))))
            {
                // A successfully copied native image is independent of later clipboard changes.
                var image = await Read(() => Task.Run(() => NativeClipboard.ReadNativeImage(
                    code => _context?.LogWarn(ClassName, $"Native image decode failed (HRESULT 0x{code:X8}); trying next format."),
                    readContext)), owned: true, retryOnNull: false);

                if (image == null && Active() && Current())
                {
                    image = await Read<BitmapSource>(async () =>
                    {
                        try
                        {
                            var view = Clipboard.GetContent();
                            if (view != null && IsDataImage(view))
                            {
                                var bitmap = await GetImageContentAsync(view,
                                    code => _context?.LogWarn(ClassName, $"WinRT image read failed (HRESULT 0x{code:X8})."));
                                if (bitmap != null) return bitmap;
                            }
                        }
                        catch (COMException ex) when (ex.HResult == DV_E_FORMATETC || ex.HResult == DV_E_TYMED ||
                            ex.HResult == DV_E_CLIPFORMAT || ex.HResult == CLIPBOARD_E_BAD_DATA)
                        {
                            _context?.LogWarn(ClassName, $"WinRT image format unavailable (HRESULT 0x{ex.HResult:X8}); trying WPF fallback.");
                        }
                        if (!Active() || !Current()) return null;
                        return await Win32Helper.StartSTATaskAsync(() =>
                        {
                            if (!Active() || !Current()) return null;
                            var bitmap = System.Windows.Clipboard.GetImage();
                            if (bitmap?.CanFreeze == true) bitmap.Freeze();
                            return bitmap?.IsFrozen == true ? bitmap : null;
                        });
                    });
                }

                if (image != null)
                {
                    monitor.TryPublish(generation, image, DataType.Image, source);
                    return;
                }
                if (!Active() || !Current()) return;
                _context?.LogWarn(ClassName, "Image capture failed after bounded retries.");
            }

            if (!Active() || !Current()) return;
            // Prefer a complete owned Unicode/RTF snapshot over two separate
            // clipboard opens (materialize then WinRT), which can race PasteBar.
            if (formats.Texts && NativeClipboard.HasNativeText())
            {
                var native = await Read(() => Task.Run(() => NativeClipboard.ReadNativeText(readContext)),
                    owned: true, retryOnNull: false);
                if (native != null)
                {
                    var plain = native.Plain;
                    var rich = native.Rich;
                    // If the native RTF representation is unsupported, try WinRT
                    // without sacrificing the already-owned Unicode text on failure.
                    if (native.RequiresRichFallback && Active() && Current())
                    {
                        try
                        {
                            rich = await Read<string>(async () =>
                            {
                                var view = Clipboard.GetContent();
                                return view != null && IsDataRichText(view) ? await view.GetRtfAsync() : null;
                            }, retryOnNull: false) ?? string.Empty;
                        }
                        catch (COMException ex)
                        {
                            _context?.LogWarn(ClassName, $"Rich text fallback failed (HRESULT 0x{ex.HResult:X8}).");
                        }
                    }
                    if (!Active()) return;
                    if (plain.Length == 0 && rich.Length != 0)
                        plain = await Win32Helper.StartSTATaskAsync(() => StringUtils.ConvertRtfToPlainText(rich)) ?? string.Empty;
                    var type = rich.Length == 0 ? DataType.PlainText : DataType.RichText;
                    monitor.TryPublish(generation, type == DataType.PlainText ? plain : rich,
                        type, source, plain, rich);
                    return;
                }
            }

            if (!Active() || !Current()) return;
            dataObj ??= await GetView();
            if (dataObj == null) return;
            if (formats.Texts && IsDataText(dataObj))
            {
                var captured = await Read<Tuple<string, string, DataType>>(async () =>
                {
                    if (!Active() || !Current()) return null;
                    var view = Clipboard.GetContent();
                    if (view == null || !IsDataText(view)) return null;
                    var (plain, rich, type) = await GetTextContentAsync(view);
                    if (plain.Length == 0 && rich.Length == 0) return null;
                    if (plain.Length == 0 && rich.Length != 0)
                        plain = await Win32Helper.StartSTATaskAsync(() => StringUtils.ConvertRtfToPlainText(rich)) ?? string.Empty;
                    return Tuple.Create(plain, rich, type);
                });
                if (captured != null)
                {
                    monitor.TryPublish(generation, captured.Item3 == DataType.PlainText ? captured.Item1 : captured.Item2,
                        captured.Item3, source, captured.Item1, captured.Item2);
                    return;
                }
                // A provider can advertise text and return an empty value. Use
                // WPF's independent STA read as the last guarded fallback.
                if (Active() && Current())
                {
                    var plain = await Read(() => Win32Helper.StartSTATaskAsync(() => System.Windows.Clipboard.GetText()), retryOnNull: false);
                    if (!string.IsNullOrEmpty(plain))
                        monitor.TryPublish(generation, plain, DataType.PlainText, source, plain);
                }
            }
            else if (formats.Files && IsDataFiles(dataObj))
            {
                var files = await Read<string[]>(async () =>
                {
                    if (!await Task.Run(() => NativeClipboard.PrepareFiles(readContext)))
                        return null;
                    if (!Active() || !Current()) return null;
                    var view = Clipboard.GetContent();
                    return view != null && IsDataFiles(view) ? await GetFilesContentAsync(view) : null;
                });
                if (files is { Length: > 0 })
                    monitor.TryPublish(generation, files, DataType.Files, source);
                else if (Active() && Current())
                {
                    var view = Clipboard.GetContent();
                    if (view == null || !Current()) return;
                    var text = IsDataPlainText(view) ? await GetTextAsync(view) : string.Empty;
                    if (Current()) monitor.TryPublish(generation, view, DataType.Other, source, text);
                }
            }
            else if (formats.Others && !IsDataFiles(dataObj) && Current())
                monitor.TryPublish(generation, dataObj, DataType.Other, source);
        }
        catch (AccessViolationException)
        {
            // Use-cases such as Remote Desktop usage might throw this exception.
            // Applications with Administrative privileges can however override
            // this exception when run in a production environment.
        }
        catch (COMException e) when (e.HResult == CLIPBOARD_E_CANT_OPEN)
        {
            _context?.LogWarn(ClassName, $"Clipboard read contention (HRESULT 0x{e.HResult:X8}).");
        }
        catch (COMException e) when (e.HResult == CLIPBOARD_E_BAD_DATA)
        {
            // Sometimes data on clipboard is invalid.
            // System.Runtime.InteropServices.COMException (0x800401D3)
            // Bad data in clipboard (0x800401D3 (CLIPBRD_E_BAD_DATA))
        }
        catch (COMException e) when (e.HResult == RPC_SERVER_UNAVAILABLE)
        {
            // Sometimes the clipboard is locked and cannot be accessed.
            // System.Runtime.InteropServices.COMException (0x800706BA)
            // RPC server is unavailable (0x800706BA (RPC_E_SERVER_UNAVAILABLE))
        }
        catch (COMException e) when (e.HResult == DV_E_FORMATETC || e.HResult == DV_E_TYMED || e.HResult == DV_E_CLIPFORMAT)
        {
            // Handle clipboard format-related errors that can occur with remote desktop or virtual items.
            // System.Runtime.InteropServices.COMException (0x80040064): Invalid FORMATETC structure (DV_E_FORMATETC) - The "FileGroupDescriptorW" format contains a virtual folder item that cannot be represented as a StorageItem object.
            // System.Runtime.InteropServices.COMException (0x80040069): Invalid tymed (DV_E_TYMED) - DataPackage does not support the type of storage medium provided by the source app.
            // System.Runtime.InteropServices.COMException (0x8004006A): Invalid clipboard format (DV_E_CLIPFORMAT) - The clipboard format is not supported.
        }
        catch (Exception e)
        {
            _context?.LogWarn(ClassName, $"Clipboard capture failed (HRESULT 0x{e.HResult:X8}).");
        }
        finally
        {
            if (entered) _captureGate.Release();
        }
    }

    #region Helper Methods

    public static bool IsDataImage(DataPackageView dataObj)
    {
        return dataObj.Contains(StandardDataFormats.Bitmap);
    }

    public static bool IsDataText(DataPackageView dataObj)
    {
        return IsDataPlainText(dataObj) || IsDataRichText(dataObj);
    }

    private static bool IsDataPlainText(DataPackageView dataObj)
    {
        return dataObj.Contains(StandardDataFormats.Text) ||
            dataObj.Contains("AnsiText") ||
            dataObj.Contains("OEMText") ||
            dataObj.Contains("TEXT");
    }

    private static bool IsDataRichText(DataPackageView dataObj)
    {
        return dataObj.Contains(StandardDataFormats.Rtf);
    }

    public static bool IsDataFiles(DataPackageView dataObj)
    {
        return dataObj.Contains(StandardDataFormats.StorageItems);
    }

    public static async Task<BitmapImage?> GetImageContentAsync(DataPackageView dataObj, Action<int>? onError = null)
    {
        try
        {
            if (await dataObj.GetBitmapAsync() is RandomAccessStreamReference imageReceived)
            {
                // Open the stream reference
                using var imageStream = await imageReceived.OpenReadAsync();

                // Convert to .NET stream and copy to MemoryStream
                using var netStream = imageStream.AsStreamForRead();
                using var memoryStream = new MemoryStream();
                await netStream.CopyToAsync(memoryStream);
                memoryStream.Position = 0; // Reset position for reading

                try
                {
                    // Create and configure BitmapImage
                    var capturedImage = new BitmapImage();
                    capturedImage.BeginInit();
                    capturedImage.CacheOption = BitmapCacheOption.OnLoad; // Critical for immediate load
                    capturedImage.StreamSource = memoryStream;
                    capturedImage.EndInit();

                    // Enable cross-thread access
                    if (capturedImage.CanFreeze)
                    {
                        capturedImage.Freeze();
                    }

                    return capturedImage.IsFrozen ? capturedImage : null;
                }
                catch (NotSupportedException ex) when (ex.InnerException is COMException comEx && (uint)comEx.HResult == 0x88982F50)
                {
                    onError?.Invoke(comEx.HResult);
                }
            }
        }
        catch (Exception e)
        {
            onError?.Invoke(e.HResult);
        }

        return null;
    }

    public static async Task<(string, string, DataType)> GetTextContentAsync(DataPackageView dataObj)
    {
        var plainText = string.Empty;
        if (IsDataPlainText(dataObj))
        {
            plainText = await GetTextAsync(dataObj) ?? string.Empty;
        }

        var richText = string.Empty;
        if (IsDataRichText(dataObj))
        {
            try { richText = await dataObj.GetRtfAsync() ?? string.Empty; }
            catch (COMException ex) when (plainText.Length != 0 && (ex.HResult == DV_E_FORMATETC ||
                ex.HResult == DV_E_TYMED || ex.HResult == DV_E_CLIPFORMAT || ex.HResult == CLIPBOARD_E_BAD_DATA))
            {
                // Keep the valid plain representation if the advertised rich
                // representation cannot be read.
            }
        }

        return (plainText, richText, string.IsNullOrEmpty(richText) ? DataType.PlainText : DataType.RichText);
    }

    /// <summary>
    /// Inspired from: https://github.com/WindowSill-app/WindowSill.ClipboardHistory
    /// </summary>
    private static async Task<string> GetTextAsync(DataPackageView dataObj)
    {
        foreach (var format in new[] { StandardDataFormats.Text, "AnsiText", "OEMText", "TEXT" })
        {
            if (!dataObj.Contains(format)) continue;
            try
            {
                var text = format == StandardDataFormats.Text ? await dataObj.GetTextAsync()
                    : await dataObj.GetDataAsync(format) as string;
                if (!string.IsNullOrEmpty(text)) return text;
            }
            catch (COMException ex) when (ex.HResult == DV_E_FORMATETC || ex.HResult == DV_E_TYMED ||
                ex.HResult == DV_E_CLIPFORMAT || ex.HResult == CLIPBOARD_E_BAD_DATA)
            {
                // A format can be advertised but unavailable. Try the next.
            }
        }
        return string.Empty;
    }

    public static async Task<string[]?> GetFilesContentAsync(DataPackageView dataObj)
    {
        // Edited from: FilesystemHelper.cs in https://github.com/files-community/Files
        if (await dataObj.GetStorageItemsAsync() is IReadOnlyList<IStorageItem> source)
        {
            var itemsList = new List<string>();
            foreach (var item in source)
            {
                try
                {
                    if (!string.IsNullOrEmpty(item.Path))
                        itemsList.Add(item.Path);
                }
                catch (Exception ex) when (ex.HResult == DV_E_FORMATETC || ex.HResult == DV_E_TYMED || ex.HResult == DV_E_CLIPFORMAT)
                {
                    // Not support for files from remote desktop
                }
                catch (Exception)
                {
                    // ignored
                }
            }

            return [.. itemsList];
        }

        return null;
    }

    #endregion

    #endregion

    #endregion

    #region IDisposable

    private bool _disposed;

    /// <summary>
    /// Disposes of the clipboard-monitoring resources.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    // <summary>
    /// Disposes all the resources associated with this component.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            StopMonitoring();
        }
    }

    #endregion
}
