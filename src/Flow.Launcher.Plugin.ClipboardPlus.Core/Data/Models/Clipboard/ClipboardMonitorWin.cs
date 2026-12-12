// Copyright (c) 2025 Jack251970
// Licensed under the Apache License. See the LICENSE.

using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Windows.Media.Imaging;

namespace Flow.Launcher.Plugin.ClipboardPlus.Core.Data.Models;

/// <summary>
/// ClipboardMonitorWin is a class that monitors the clipboard
/// </summary>
[SupportedOSPlatform("windows10.0.10240.0")]
public class ClipboardMonitorWin : IClipboardMonitor
{
    #region Fields

    private static string ClassName => nameof(ClipboardMonitorWin);

    private PluginInitContext? _context;

    private ClipboardHandleWin _clipboardHandle = new();
    private ObservableDataFormats _observableFormats = new();
    private readonly List<string> _excludedPaths = [];

    private readonly MonitoringSession _session = new();
    private readonly object _lifecycleGate = new();
    private bool _observeLastEntry;

    #endregion

    #region Properties

    #region Browsable

    public bool MonitorClipboard
    {
        get => _session.Enabled;
        set => _session.Enabled = value;
    }

    public bool ObserveLastEntry
    {
        get => _observeLastEntry;
        set => _observeLastEntry = value;
    }

    public ObservableDataFormats ObservableFormats
    {
        get => _observableFormats;
        set => _observableFormats = value;
    }

    #endregion

    #region Non-browsable

    public string ClipboardText { get; internal set; } = string.Empty;
    public string ClipboardRtfText { get; internal set; } = string.Empty;
    public object? ClipboardObject { get; internal set; } = null;
    public BitmapSource? ClipboardImage { get; internal set; }
    public string ClipboardFile { get; internal set; } = string.Empty;
    public List<string> ClipboardFiles { get; internal set; } = [];

    #endregion

    #endregion

    #region Constructors

    public ClipboardMonitorWin()
    {
        SetDefaults();
    }

    public void SetContext(PluginInitContext context)
    {
        _context = context;
        _clipboardHandle.SetContext(context);
    }

    #endregion

    #region Methods

    #region Public

    /// <summary>
    /// Starts the clipboard-monitoring process and
    /// initializes the system clipboard-access handle.
    /// </summary>
    public void StartMonitoring()
    {
        lock (_lifecycleGate)
        {
            if (!_session.Start()) return;
            try { _clipboardHandle.StartMonitoring(); }
            catch { _session.Stop(); throw; }
        }
    }

    /// <summary>
    /// Pauses the clipboard-monitoring process.
    /// </summary>
    public void PauseMonitoring()
    {
        if (MonitorClipboard)
        {
            MonitorClipboard = false;
            _context?.LogDebug(ClassName, "Clipboard monitoring paused.");
        }
    }

    /// <summary>
    /// Resumes the clipboard-monitoring process.
    /// </summary>
    public void ResumeMonitoring()
    {
        if (!MonitorClipboard)
        {
            MonitorClipboard = true;
            _context?.LogDebug(ClassName, "Clipboard monitoring resumed.");
        }
    }

    /// <summary>
    /// Ends the clipboard-monitoring process and
    /// shuts the system clipboard-access handle.
    /// </summary>
    public void StopMonitoring()
    {
        lock (_lifecycleGate)
        {
            if (!_session.Stop()) return;
            _clipboardHandle.StopMonitoring();
            _context?.LogDebug(ClassName, "Clipboard monitoring stopped.");
        }
    }

    /// <summary>
    /// Clears the clipboard of all data.
    /// </summary>
    public void CleanClipboard()
    {
        ClipboardText = string.Empty;
        ClipboardRtfText = string.Empty;
        ClipboardObject = null;
        ClipboardImage = null;
        ClipboardFile = string.Empty;
        ClipboardFiles.Clear();
    }

    /// <summary>
    /// Adds a file system path to the collection of excluded paths.
    /// </summary>
    /// <remarks>Use this method to prevent the specified path from being processed or included in operations
    /// that consider excluded paths. Paths added are not validated for existence.</remarks>
    /// <param name="path">The file system path to exclude. Cannot be null or empty.</param>
    public void AddExcludedPath(string path)
    {
        lock (_excludedPaths)
        {
            _excludedPaths.Add(path);
        }
    }

    /// <summary>
    /// Removes the specified path from the collection of excluded paths, if it exists.
    /// </summary>
    /// <param name="path">The path to remove from the excluded paths collection. Cannot be null or empty.</param>
    public void RemoveExcludedPath(string path)
    {
        lock (_excludedPaths)
        {
            _excludedPaths.Remove(path);
        }
    }

    /// <summary>
    /// Removes all excluded paths from the collection.
    /// </summary>
    /// <remarks>This method clears the entire set of excluded paths, allowing all previously excluded paths
    /// to be considered in subsequent operations. Thread safety is ensured during the operation.</remarks>
    public void ClearExcludedPath()
    {
        lock (_excludedPaths)
        {
            _excludedPaths.Clear();
        }
    }

    #endregion

    #region Private

    /// <summary>
    /// Apply library-default settings and launch code.
    /// </summary>
    private void SetDefaults()
    {
        _clipboardHandle.ClipboardMonitorInstance = this;

        MonitorClipboard = true;
        ObserveLastEntry = true;

        StartMonitoring();
    }

    internal bool TryGetGeneration(out long generation) => _session.TryGetGeneration(out generation);
    internal bool IsGenerationCurrent(long generation) => _session.IsCurrent(generation);
    public bool TryAdmit(long generation) => _session.TryAdmit(generation);

    internal void TryPublish(long generation, object? content, DataType type, SourceApplication source,
        string plainText = "", string richText = "")
    {
        var args = new ClipboardChangedEventArgs(content, type, source, generation, plainText, richText);
        if (!_session.TryUpdate(generation, () =>
        {
            switch (type)
            {
                case DataType.Image:
                    ClipboardImage = (BitmapSource?)content;
                    break;
                case DataType.PlainText:
                case DataType.RichText:
                    ClipboardText = plainText;
                    ClipboardRtfText = richText;
                    break;
                case DataType.Files:
                    if (content is string[] files && files.Length > 0)
                    {
                        ClipboardFiles.Clear();
                        ClipboardFiles.AddRange(files);
                        ClipboardFile = files[0];
                    }
                    break;
                case DataType.Other:
                    ClipboardObject = content;
                    ClipboardText = plainText;
                    break;
            }
        })) return;
        // Never invoke a subscriber while holding the session lock.
        ClipboardChanged?.Invoke(this, args);
    }

    internal bool IsPathExcluded(string path)
    {
        lock (_excludedPaths)
        {
            foreach (var item in _excludedPaths)
            {
                if (string.Equals(item, path, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }

    #endregion

    #endregion

    #region Events

    #region Public

    #region Event Handlers

    public event EventHandler<ClipboardChangedEventArgs>? ClipboardChanged = null;

    #endregion

    #endregion

    #endregion

    #region IDisposable

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing) return;
        lock (_lifecycleGate)
        {
            if (!_session.Dispose()) return;
            _clipboardHandle.Dispose();
            CleanClipboard();
        }
    }

    #endregion
}
