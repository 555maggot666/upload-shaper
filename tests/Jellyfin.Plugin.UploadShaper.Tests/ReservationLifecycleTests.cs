using Jellyfin.Plugin.UploadShaper.Core;
using Xunit;
using static Jellyfin.Plugin.UploadShaper.Tests.T;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class ReservationLifecycleTests
{
    private static (ReservationAllocator A, List<(ReservationInfo Info, ReleaseReason Reason)> Events) Create(AllocatorSettings? s = null)
    {
        var a = new ReservationAllocator(s ?? Settings());
        var events = new List<(ReservationInfo, ReleaseReason)>();
        a.Released += (i, r) => events.Add((i, r));
        return (a, events);
    }

    [Fact]
    public void NewReservation_IsPending_WithExpiryOfMaxGracePendingTimeout()
    {
        var (a, _) = Create();
        var r = a.Acquire(Req(1), T0);
        Assert.Equal(T0 + AllocatorSettings.PendingTimeout, r.Reservation!.ExpiresAt);

        var (b, _) = Create(Settings(grace: TimeSpan.FromSeconds(300)));
        Assert.Equal(T0 + TimeSpan.FromSeconds(300), b.Acquire(Req(1), T0).Reservation!.ExpiresAt);
    }

    [Fact]
    public void Pending_WithoutPlaybackStart_ExpiresAfterMaxGracePending()
    {
        var (a, events) = Create();
        a.Acquire(Req(1), T0);

        Assert.Single(a.Snapshot(T0 + TimeSpan.FromSeconds(119)).Reservations);
        Assert.Empty(events);

        Assert.Empty(a.Snapshot(T0 + TimeSpan.FromSeconds(120)).Reservations);
        var ev = Assert.Single(events);
        Assert.Equal(ReleaseReason.Expired, ev.Reason);
    }

    [Fact]
    public void Confirm_MakesActive_NoExpiry()
    {
        var (a, events) = Create();
        a.Acquire(Req(1), T0);
        a.Confirm(Sess(1), null, T0);
        var snap = a.Snapshot(T0 + TimeSpan.FromHours(5));
        Assert.Null(Assert.Single(snap.Reservations).ExpiresAt);
        Assert.Empty(events);
    }

    [Fact]
    public void Confirm_WithoutReservation_IsNoOp()
    {
        var (a, _) = Create();
        a.Confirm(Sess(1), null, T0);
        Assert.Empty(a.Snapshot(T0).Reservations);
    }

    [Fact]
    public void BeginRelease_FreesAfterGrace_WithReasonStopped()
    {
        var (a, events) = Create();
        a.Acquire(Req(1), T0);
        a.Confirm(Sess(1), null, T0);
        a.BeginRelease(Sess(1), Item(1), T0);

        Assert.Single(a.Snapshot(T0 + TimeSpan.FromSeconds(29)).Reservations);
        Assert.Empty(a.Snapshot(T0 + Grace).Reservations);
        Assert.Equal(ReleaseReason.Stopped, Assert.Single(events).Reason);
    }

    [Fact]
    public void BeginRelease_WithOtherItem_IsIgnored_NullItemMatchesAny()
    {
        var (a, _) = Create();
        a.Acquire(Req(1, item: 1), T0);
        a.Confirm(Sess(1), null, T0);

        a.BeginRelease(Sess(1), Item(2), T0);
        Assert.Null(a.Snapshot(T0).Reservations[0].ExpiresAt);

        a.BeginRelease(Sess(1), null, T0);
        Assert.Equal(T0 + Grace, a.Snapshot(T0).Reservations[0].ExpiresAt);
    }

    [Fact]
    public void SeekOrRestartWithinGrace_IsReused_SingleReservation_SnapshotCountsOnce()
    {
        var (a, events) = Create();
        Assert.Equal(AcquireOutcome.Granted, a.Acquire(Req(1), T0).Outcome);
        a.Confirm(Sess(1), null, T0);
        a.BeginRelease(Sess(1), Item(1), T0);

        var again = a.Acquire(Req(1), T0 + TimeSpan.FromSeconds(10));
        Assert.Equal(AcquireOutcome.Reused, again.Outcome);
        Assert.Equal(10, again.Mbps());

        var snap = a.Snapshot(T0 + TimeSpan.FromSeconds(10));
        Assert.Single(snap.Reservations);
        Assert.Equal(10 * M, snap.Usage.ReservedBps);
        Assert.Empty(events);
        // Pending again: expires after max(grace, 120 s), no longer after the grace period.
        Assert.Equal(T0 + TimeSpan.FromSeconds(130), snap.Reservations[0].ExpiresAt);
    }

    [Fact]
    public void ReuseWhileActive_KeepsSizeAndSince()
    {
        var (a, _) = Create();
        a.Acquire(Req(1), T0);
        a.Confirm(Sess(1), null, T0);
        var r = a.Acquire(Req(1), T0 + TimeSpan.FromMinutes(5));
        Assert.Equal(AcquireOutcome.Reused, r.Outcome);
        Assert.Equal(T0, r.Reservation!.Since);
    }

    [Fact]
    public void OtherItemInSameSession_ReplacesReservation_ReleasedReplaced_NewReservationGranted()
    {
        var (a, events) = Create(Settings(capacityMbps: 10, reserveMbps: 0));
        var first = a.Acquire(Req(1, item: 1), T0);
        a.Confirm(Sess(1), null, T0);

        var second = a.Acquire(Req(1, item: 2), T0);
        Assert.Equal(AcquireOutcome.Granted, second.Outcome);
        Assert.Equal(10, second.Mbps()); // the old reservation is free at once, so the highest limit fits
        var snap = a.Snapshot(T0);
        var only = Assert.Single(snap.Reservations);
        Assert.Equal(Item(2), only.ItemId);
        var ev = Assert.Single(events);
        Assert.Equal(ReleaseReason.Replaced, ev.Reason);
        Assert.Equal(first.Reservation!.ItemId, ev.Info.ItemId);
    }

    [Fact]
    public void Reconcile_OrphanedReservation_FirstGrace_ThenFree_WithReasonOrphaned()
    {
        var (a, events) = Create();
        a.Acquire(Req(1), T0);
        a.Confirm(Sess(1), null, T0);
        var empty = Playing();

        var t1 = T0 + TimeSpan.FromSeconds(15);
        Assert.Empty(a.Reconcile(empty, t1));
        Assert.Equal(t1 + Grace, Assert.Single(a.Snapshot(t1).Reservations).ExpiresAt);

        // Another reconciliation does not extend the grace period.
        Assert.Empty(a.Reconcile(empty, t1 + TimeSpan.FromSeconds(15)));
        Assert.Single(a.Snapshot(t1 + TimeSpan.FromSeconds(15)).Reservations);

        var removed = a.Reconcile(empty, t1 + Grace);
        Assert.Single(removed);
        var ev = Assert.Single(events);
        Assert.Equal(ReleaseReason.Orphaned, ev.Reason);
        Assert.Empty(a.Snapshot(t1 + Grace).Reservations);
    }

    [Fact]
    public void Reconcile_Heals_WhenSessionPlaysAgain()
    {
        var (a, events) = Create();
        a.Acquire(Req(1), T0);
        a.Confirm(Sess(1), null, T0);
        a.Reconcile(Playing(), T0 + TimeSpan.FromSeconds(15));
        Assert.NotNull(a.Snapshot(T0 + TimeSpan.FromSeconds(15)).Reservations[0].ExpiresAt);

        a.Reconcile(Playing((1, 1)), T0 + TimeSpan.FromSeconds(30));
        var snap = a.Snapshot(T0 + TimeSpan.FromMinutes(10));
        Assert.Null(Assert.Single(snap.Reservations).ExpiresAt);
        Assert.Empty(events);
    }

    [Fact]
    public void Reconcile_LeavesPendingReservationAlone_UntilItsTimeout()
    {
        var (a, events) = Create();
        a.Acquire(Req(1), T0);
        a.Reconcile(Playing(), T0 + TimeSpan.FromSeconds(60));
        Assert.Single(a.Snapshot(T0 + TimeSpan.FromSeconds(60)).Reservations);
        Assert.Empty(events);
    }

    [Fact]
    public void Acquire_RemovesDueReservationsFirst_SoTheUploadIsFree()
    {
        var (a, events) = Create(Settings(capacityMbps: 10, reserveMbps: 0));
        a.Acquire(Req(1), T0);
        a.Confirm(Sess(1), null, T0);
        a.BeginRelease(Sess(1), null, T0);

        var r = a.Acquire(Req(2), T0 + Grace);
        Assert.Equal(AcquireOutcome.Granted, r.Outcome);
        Assert.Equal(10, r.Mbps());
        Assert.Equal(ReleaseReason.Stopped, Assert.Single(events).Reason);
    }

    [Fact]
    public void ReleasedEvent_IsRaisedOutsideLock_HandlerMayCallBackIntoAllocator()
    {
        var a = new ReservationAllocator(Settings());
        var later = T0 + TimeSpan.FromMinutes(5);
        var returned = false;
        // Another thread needs the lock: it would block here if the event were still raised under the lock.
        a.Released += (_, _) => returned = Task.Run(() => a.Snapshot(later)).Wait(TimeSpan.FromSeconds(2));
        a.Acquire(Req(1), T0);
        a.Snapshot(later); // triggers Expired
        Assert.True(returned);
    }

    [Fact]
    public void State_Pending_Active_Releasing_AndBackToPendingOnReuse()
    {
        var (a, _) = Create();
        a.Acquire(Req(1), T0);
        Assert.Equal(ReservationState.Pending, a.Snapshot(T0).Reservations[0].State);
        a.Confirm(Sess(1), null, T0);
        Assert.Equal(ReservationState.Active, a.Snapshot(T0).Reservations[0].State);
        a.BeginRelease(Sess(1), null, T0);
        Assert.Equal(ReservationState.Releasing, a.Snapshot(T0).Reservations[0].State);
        a.Acquire(Req(1), T0 + TimeSpan.FromSeconds(5));
        Assert.Equal(ReservationState.Pending, a.Snapshot(T0).Reservations[0].State);
    }

    [Fact]
    public void BeginRelease_OnPendingReservation_StartsGrace_StateReleasing()
    {
        var (a, _) = Create();
        a.Acquire(Req(1), T0);
        a.BeginRelease(Sess(1), null, T0);
        var reservation = Assert.Single(a.Snapshot(T0).Reservations);
        Assert.Equal(ReservationState.Releasing, reservation.State);
        Assert.Equal(T0 + Grace, reservation.ExpiresAt);
    }

    [Fact]
    public void GraceBoundary_OneSecondBefore_IsReused_AtGrace_IsNewGrant()
    {
        var (a, events) = Create();
        a.Acquire(Req(1), T0);
        a.Confirm(Sess(1), null, T0);
        a.BeginRelease(Sess(1), Item(1), T0);

        var before = a.Acquire(Req(1), T0 + Grace - TimeSpan.FromSeconds(1));
        Assert.Equal(AcquireOutcome.Reused, before.Outcome);
        Assert.Equal(T0, before.Reservation!.Since);
        Assert.Empty(events);

        var (b, eventsB) = Create();
        b.Acquire(Req(1), T0);
        b.Confirm(Sess(1), null, T0);
        b.BeginRelease(Sess(1), Item(1), T0);
        var at = b.Acquire(Req(1), T0 + Grace);
        Assert.Equal(AcquireOutcome.Granted, at.Outcome);
        Assert.Equal(T0 + Grace, at.Reservation!.Since);
        Assert.Equal(ReleaseReason.Stopped, Assert.Single(eventsB).Reason);
    }

    [Fact]
    public void Reconcile_SessionPlaysOtherItem_ActiveReservationIsOrphaned_NotConfirmed()
    {
        var (a, events) = Create();
        a.Acquire(Req(1, item: 1), T0);
        a.Confirm(Sess(1), null, T0);
        var t1 = T0 + TimeSpan.FromSeconds(15);

        a.Reconcile(Playing((1, 2)), t1);
        var reservation = Assert.Single(a.Snapshot(t1).Reservations);
        Assert.Equal(ReservationState.Releasing, reservation.State);
        Assert.Equal(t1 + Grace, reservation.ExpiresAt);

        a.Reconcile(Playing((1, 2)), t1 + Grace);
        Assert.Empty(a.Snapshot(t1 + Grace).Reservations);
        Assert.Equal(ReleaseReason.Orphaned, Assert.Single(events).Reason);
    }

    [Fact]
    public void Confirm_ForOtherItem_DoesNotReactivateOrphanedReservation()
    {
        var (a, events) = Create();
        a.Acquire(Req(1, item: 1), T0);
        a.Confirm(Sess(1), null, T0);
        var t1 = T0 + TimeSpan.FromSeconds(15);
        a.Reconcile(Playing((1, 2)), t1);

        a.Confirm(Sess(1), Item(2), t1);
        Assert.Equal(ReservationState.Releasing, Assert.Single(a.Snapshot(t1).Reservations).State);

        a.Reconcile(Playing((1, 2)), t1 + Grace);
        Assert.Empty(a.Snapshot(t1 + Grace).Reservations);
        Assert.Equal(ReleaseReason.Orphaned, Assert.Single(events).Reason);
    }

    [Fact]
    public void Reconcile_SessionPlaysOtherItem_PendingReservationStaysPending_UntilTimeout()
    {
        var (a, events) = Create();
        a.Acquire(Req(1, item: 1), T0);

        var t = T0 + TimeSpan.FromSeconds(60);
        a.Reconcile(Playing((1, 2)), t);
        Assert.Equal(ReservationState.Pending, Assert.Single(a.Snapshot(t).Reservations).State);
        Assert.Empty(events);

        Assert.Empty(a.Snapshot(T0 + AllocatorSettings.PendingTimeout).Reservations);
        Assert.Equal(ReleaseReason.Expired, Assert.Single(events).Reason);
    }

    [Fact]
    public void Reconcile_SessionPlaysReservationItem_ConfirmsPendingReservation()
    {
        var (a, _) = Create();
        a.Acquire(Req(1, item: 1), T0);
        a.Reconcile(Playing((1, 1)), T0 + TimeSpan.FromSeconds(15));
        var reservation = Assert.Single(a.Snapshot(T0 + TimeSpan.FromHours(1)).Reservations);
        Assert.Equal(ReservationState.Active, reservation.State);
        Assert.Null(reservation.ExpiresAt);
    }

    [Fact]
    public void ConfirmAfterBeginRelease_Heals_ReservationIsActiveAgain()
    {
        // Intended: PlaybackStart/Progress after the stop event (e.g. seek, restart) ends the grace period.
        var (a, events) = Create();
        a.Acquire(Req(1), T0);
        a.Confirm(Sess(1), null, T0);
        a.BeginRelease(Sess(1), null, T0);

        a.Confirm(Sess(1), null, T0);
        var reservation = Assert.Single(a.Snapshot(T0 + TimeSpan.FromHours(1)).Reservations);
        Assert.Equal(ReservationState.Active, reservation.State);
        Assert.Empty(events);
    }

    [Fact]
    public void ReconcileAfterBeginRelease_Heals_WhenSessionPlaysSameItem()
    {
        var (a, events) = Create();
        a.Acquire(Req(1), T0);
        a.Confirm(Sess(1), null, T0);
        a.BeginRelease(Sess(1), null, T0);

        // The client reported again after the stop.
        var playing = new Dictionary<SessionKey, PlayingStream> { [Sess(1)] = T.Stream(1, reportedAt: T0 + TimeSpan.FromSeconds(5)) };
        a.Reconcile(playing, T0 + TimeSpan.FromSeconds(10));
        Assert.Equal(ReservationState.Active, Assert.Single(a.Snapshot(T0 + TimeSpan.FromHours(1)).Reservations).State);
        Assert.Empty(events);
    }

    private static AllocatorSettings Saver() => Settings() with { FixedLimitBps = 2_500_000 };

    [Fact]
    public void RunningStream_KeepsItsLimit_AlsoOnSeek_WhenTheSaverIsSwitched()
    {
        var (a, _) = Create();
        a.Acquire(Req(1), T0);
        a.Confirm(Sess(1), null, T0);

        a.UpdateSettings(Saver());
        a.BeginRelease(Sess(1), Item(1), T0);
        var seek = a.Acquire(Req(1), T0 + TimeSpan.FromSeconds(1));
        Assert.Equal((AcquireOutcome.Reused, 10 * M), (seek.Outcome, seek.LimitBps!.Value));

        a.UpdateSettings(Settings());
        Assert.Equal(10, a.Acquire(Req(1), T0 + TimeSpan.FromSeconds(2)).Mbps());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestartAfterRequestStop_GetsANewLimit_BeforeAndAfterTheStopEvent(bool stopEventFirst)
    {
        var (a, events) = Create();
        a.Acquire(Req(1), T0);
        a.Confirm(Sess(1), null, T0);
        a.UpdateSettings(Saver());

        a.RequestStop(Sess(1), T0);
        if (stopEventFirst)
        {
            a.BeginRelease(Sess(1), Item(1), T0);
        }

        var again = a.Acquire(Req(1), T0);

        Assert.Equal((AcquireOutcome.Granted, 2_500_000L), (again.Outcome, again.LimitBps!.Value));
        Assert.Equal(2_500_000, Assert.Single(a.Snapshot(T0).Reservations).ReservedBps);
        Assert.Equal(stopEventFirst ? ReleaseReason.Stopped : ReleaseReason.Replaced, Assert.Single(events).Reason);
        if (!stopEventFirst)
        {
            // The stop event of the old playback arrives late.
            a.BeginRelease(Sess(1), Item(1), T0);
        }

        // The new reservation is an ordinary one again.
        a.Confirm(Sess(1), null, T0);
        var reservation = Assert.Single(a.Snapshot(T0).Reservations);
        Assert.Equal((ReservationState.Active, 2_500_000L), (reservation.State, reservation.LimitBps));
        Assert.Equal(AcquireOutcome.Reused, a.Acquire(Req(1), T0).Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequestStop_EndsTheReservationWithoutGrace_OnceItStops(bool reconciled)
    {
        var (a, events) = Create();
        a.Acquire(Req(1), T0);
        a.Confirm(Sess(1), null, T0);
        a.RequestStop(Sess(1), T0);
        // Asked to stop is not stopped.
        Assert.Equal(ReservationState.Active, Assert.Single(a.Snapshot(T0).Reservations).State);

        if (reconciled)
        {
            a.Reconcile(Playing(), T0);
        }
        else
        {
            a.BeginRelease(Sess(1), Item(1), T0);
        }

        Assert.Empty(a.Snapshot(T0).Reservations);
        Assert.Equal(reconciled ? ReleaseReason.Orphaned : ReleaseReason.Stopped, Assert.Single(events).Reason);
    }

    [Fact]
    public void RequestStop_WithoutReservation_IsNoOp()
    {
        var (a, _) = Create();
        a.RequestStop(Sess(1), T0);
        a.Acquire(Req(1), T0);
        Assert.Equal(AcquireOutcome.Reused, a.Acquire(Req(1), T0).Outcome);
    }
}
