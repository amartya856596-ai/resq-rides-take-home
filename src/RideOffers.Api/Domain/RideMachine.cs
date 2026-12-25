namespace RideOffers.Api.Domain;

public sealed record DriverSlot(int Position, Guid DriverId);

public sealed record RideState(
    string Status,
    int CurrentIndex,
    Guid? CurrentDriverId,
    DateTimeOffset? OfferDeadline,
    IReadOnlyList<DriverSlot> Drivers);

public sealed record HistoryDraft(
    string Action,
    string Status,
    Guid? PreviousDriverId,
    Guid? NewDriverId,
    DateTimeOffset OccurredAt);

public sealed record EventDraft(string Type, DateTimeOffset OccurredAt);

public abstract record Transition
{
    private Transition()
    {
    }

    public sealed record Applied(RideState State, HistoryDraft History, EventDraft Event) : Transition;

    public sealed record Refused(RefusalReason Reason) : Transition;
}

// Callers pass "now". Accept and decline are in time only when now < deadline.
public static class RideMachine
{
    public static readonly TimeSpan OfferLifetime = TimeSpan.FromSeconds(30);

    public static Transition Create(IReadOnlyList<Guid> driverIds, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(driverIds);
        if (driverIds.Count is < 1 or > 5)
        {
            throw new ArgumentOutOfRangeException(nameof(driverIds), "A ride is offered to between 1 and 5 drivers.");
        }

        var slots = new DriverSlot[driverIds.Count];
        for (var i = 0; i < driverIds.Count; i++)
        {
            slots[i] = new DriverSlot(i, driverIds[i]);
        }

        var first = driverIds[0];
        var state = new RideState(
            RideStatus.Offered,
            CurrentIndex: 0,
            CurrentDriverId: first,
            OfferDeadline: now.Add(OfferLifetime),
            Drivers: slots);

        return new Transition.Applied(
            state,
            new HistoryDraft(RideAction.Created, RideStatus.Offered, null, first, now),
            new EventDraft(RideEventType.Offered, now));
    }

    public static Transition Accept(RideState state, Guid driverId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (RefuseIfNotOpen(state, driverId, now) is { } refusal)
        {
            return refusal;
        }

        var accepted = state with
        {
            Status = RideStatus.Accepted,
            CurrentDriverId = null,
            OfferDeadline = null
        };

        return new Transition.Applied(
            accepted,
            new HistoryDraft(RideAction.Accepted, RideStatus.Accepted, driverId, null, now),
            new EventDraft(RideEventType.Accepted, now));
    }

    public static Transition Decline(RideState state, Guid driverId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (RefuseIfNotOpen(state, driverId, now) is { } refusal)
        {
            return refusal;
        }

        return MoveToNextDriver(state, now, RideAction.Declined);
    }

    public static Transition Expire(RideState state, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Status != RideStatus.Offered)
        {
            return new Transition.Refused(RefusalReason.RideFinal);
        }

        if (state.OfferDeadline is not { } deadline || now < deadline)
        {
            return new Transition.Refused(RefusalReason.NotDue);
        }

        return MoveToNextDriver(state, now, RideAction.Expired);
    }

    private static Transition? RefuseIfNotOpen(RideState state, Guid driverId, DateTimeOffset now)
    {
        if (state.Status != RideStatus.Offered)
        {
            return new Transition.Refused(RefusalReason.RideFinal);
        }

        if (state.CurrentDriverId != driverId)
        {
            return new Transition.Refused(RefusalReason.NotOfferedToYou);
        }

        if (state.OfferDeadline is not { } deadline || now >= deadline)
        {
            return new Transition.Refused(RefusalReason.OfferExpired);
        }

        return null;
    }

    private static Transition MoveToNextDriver(RideState state, DateTimeOffset now, string action)
    {
        var previousDriverId = state.CurrentDriverId;
        var nextIndex = state.CurrentIndex + 1;
        if (nextIndex < state.Drivers.Count)
        {
            var nextDriverId = state.Drivers[nextIndex].DriverId;
            var offered = state with
            {
                Status = RideStatus.Offered,
                CurrentIndex = nextIndex,
                CurrentDriverId = nextDriverId,
                OfferDeadline = now.Add(OfferLifetime)
            };

            return new Transition.Applied(
                offered,
                new HistoryDraft(action, RideStatus.Offered, previousDriverId, nextDriverId, now),
                new EventDraft(RideEventType.Offered, now));
        }

        var unassigned = state with
        {
            Status = RideStatus.Unassigned,
            CurrentIndex = nextIndex,
            CurrentDriverId = null,
            OfferDeadline = null
        };

        return new Transition.Applied(
            unassigned,
            new HistoryDraft(action, RideStatus.Unassigned, previousDriverId, null, now),
            new EventDraft(RideEventType.Unassigned, now));
    }
}
