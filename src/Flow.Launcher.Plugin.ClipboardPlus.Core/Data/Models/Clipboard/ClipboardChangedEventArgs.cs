// Copyright (c) 2025 Jack251970
// Licensed under the Apache License. See the LICENSE.

using System;

namespace Flow.Launcher.Plugin.ClipboardPlus.Core.Data.Models;

/// <summary>
/// Provides data for the <see cref="ClipboardChanged"/> event.
/// </summary>
public class ClipboardChangedEventArgs : EventArgs
{
    public ClipboardChangedEventArgs(
        object? content,
        DataType dataType,
        SourceApplication source
    ) : this(content, dataType, source, null, null, null)
    { }

    public ClipboardChangedEventArgs(object? content, DataType dataType, SourceApplication source,
        long? monitoringGeneration, string? plainText, string? richText)
    {
        MonitoringGeneration = monitoringGeneration;
        PlainText = plainText;
        RichText = richText;
        Content = content is string[] files ? (string[])files.Clone() : content;
        DataType = dataType;

        SourceApplication = new SourceApplication(
            source.Handle,
            source.Name,
            source.Title,
            source.Path
        );
    }

    #region Properties

    /// <summary>
    /// Gets the currently copied clipboard content.
    /// </summary>
    public object? Content { get; }

    /// <summary>
    /// Gets the currently copied clipboard content-type.
    /// </summary>
    public DataType DataType { get; }

    public long? MonitoringGeneration { get; }
    public string? PlainText { get; }
    public string? RichText { get; }

    /// <summary>
    /// Gets the application from where the
    /// clipboard's content were copied.
    /// </summary>
    public SourceApplication SourceApplication { get; }

    #endregion
}
