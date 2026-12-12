using System.Threading;
using Flow.Launcher.Plugin.ClipboardPlus.Core.Data.Models;
using Xunit;

namespace Flow.Launcher.Plugin.ClipboardPlus.Core.Test;

public class HistoryRefreshTests
{
    [Fact]
    public void ReopenRefreshesOnlyChangedRetainedQueryAndCoalescesHiddenChanges()
    {
        var state = new HistoryRefreshState<string>();
        var ticket = state.Remember("cbp", CancellationToken.None);
        state.CompleteInitial(ticket);
        state.Changed();
        state.Changed();
        Assert.Null(state.TryBegin());
        state.SetVisible(true);
        var request = Assert.IsType<HistoryRefreshState<string>.Request>(state.TryBegin());
        Assert.Equal("cbp", request.Ticket.Query);
        Assert.True(state.CanPublish(request));
        Assert.False(state.Complete(request, true));
        Assert.Null(state.TryBegin());
    }

    [Fact]
    public void CopyWhileRefreshRunningSchedulesOneFollowUp()
    {
        var state = new HistoryRefreshState<string>();
        state.SetVisible(true);
        state.CompleteInitial(state.Remember("cbp", CancellationToken.None));
        state.Changed();
        var request = Assert.IsType<HistoryRefreshState<string>.Request>(state.TryBegin());
        state.Changed();
        state.Changed();
        Assert.Null(state.TryBegin());
        Assert.True(state.Complete(request, true));
        var followUp = Assert.IsType<HistoryRefreshState<string>.Request>(state.TryBegin());
        Assert.False(state.Complete(followUp, true));
        Assert.Null(state.TryBegin());
    }

    [Fact]
    public void FilteredOrSupersededQueryCannotPublishOldResults()
    {
        var state = new HistoryRefreshState<string>();
        using var source = new CancellationTokenSource();
        state.SetVisible(true);
        state.CompleteInitial(state.Remember("cbp", source.Token));
        state.Changed();
        var request = Assert.IsType<HistoryRefreshState<string>.Request>(state.TryBegin());
        source.Cancel();
        Assert.False(state.CanPublish(request));
        state.Remember(null, CancellationToken.None);
        Assert.False(state.Complete(request, false));
        state.Changed();
        Assert.Null(state.TryBegin());
    }

    [Fact]
    public void RefreshCannotPublishWhileHiddenOrAfterDispose()
    {
        var state = new HistoryRefreshState<string>();
        state.SetVisible(true);
        state.CompleteInitial(state.Remember("cbp", CancellationToken.None));
        state.Changed();
        var request = Assert.IsType<HistoryRefreshState<string>.Request>(state.TryBegin());
        state.SetVisible(false);
        Assert.False(state.CanPublish(request));
        Assert.False(state.Complete(request, false));
        state.SetVisible(true);
        var reopened = Assert.IsType<HistoryRefreshState<string>.Request>(state.TryBegin());
        state.Dispose();
        Assert.False(state.CanPublish(reopened));
        Assert.False(state.Complete(reopened, false));
        Assert.Null(state.TryBegin());
    }

    [Fact]
    public void InitialQueryAndFailedRefreshDoNotStartUnboundedWork()
    {
        var state = new HistoryRefreshState<string>();
        state.SetVisible(true);
        var ticket = state.Remember("cbp", CancellationToken.None);
        state.Changed();
        Assert.Null(state.TryBegin());
        state.CompleteInitial(ticket);
        var request = Assert.IsType<HistoryRefreshState<string>.Request>(state.TryBegin());
        Assert.False(state.Complete(request, false));
        // The next actual visibility or history event may retry.
        Assert.NotNull(state.TryBegin());
    }

    [Fact]
    public void ReopenDuringRejectedPublicationStillSchedulesFreshResults()
    {
        var state = new HistoryRefreshState<string>();
        state.SetVisible(true);
        state.CompleteInitial(state.Remember("cbp", CancellationToken.None));
        state.Changed();
        var request = Assert.IsType<HistoryRefreshState<string>.Request>(state.TryBegin());
        state.SetVisible(false);
        Assert.False(state.CanPublish(request));
        state.SetVisible(true);
        Assert.Null(state.TryBegin());
        Assert.True(state.Complete(request, false));
        var replacement = Assert.IsType<HistoryRefreshState<string>.Request>(state.TryBegin());
        Assert.True(state.CanPublish(replacement));
        Assert.False(state.Complete(replacement, true));
    }

    [Fact]
    public void ReopenRetainedQueryWithoutHistoryNotificationRefreshesOnce()
    {
        var state = new HistoryRefreshState<string>();
        state.SetVisible(true);
        state.CompleteInitial(state.Remember("cbp", CancellationToken.None));
        Assert.Null(state.TryBegin());
        state.SetVisible(false);
        state.SetVisible(true);
        var request = Assert.IsType<HistoryRefreshState<string>.Request>(state.TryBegin());
        Assert.False(state.Complete(request, true));
        Assert.Null(state.TryBegin());
    }
}
