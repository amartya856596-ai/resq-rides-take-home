using RideOffers.Api.Domain;

namespace RideOffers.UnitTests;

public class RideMachineTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly Guid Driver1 = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1");
    private static readonly Guid Driver2 = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa2");
    private static readonly Guid Driver3 = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa3");
    private static readonly Guid Stranger = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    [Fact]
    public void U01_create_offers_the_first_driver_for_thirty_seconds()
    {
        var transition = RideMachine.Create([Driver1, Driver2, Driver3], Now);

        var applied = Assert.IsType<Transition.Applied>(transition);
        Assert.Equal(RideStatus.Offered, applied.State.Status);
        Assert.Equal(0, applied.State.CurrentIndex);
        Assert.Equal(Driver1, applied.State.CurrentDriverId);
        Assert.Equal(Now.AddSeconds(30), applied.State.OfferDeadline);
        Assert.Equal([Driver1, Driver2, Driver3], applied.State.Drivers.Select(d => d.DriverId));
        Assert.Equal(RideAction.Created, applied.History.Action);
        Assert.Equal(Driver1, applied.History.NewDriverId);
        Assert.Null(applied.History.PreviousDriverId);
        Assert.Equal(RideEventType.Offered, applied.Event.Type);
    }

    [Fact]
    public void U02_current_driver_can_accept_just_before_the_deadline()
    {
        var offered = Offered();
        var at = Now.AddMilliseconds(29999);

        var applied = Assert.IsType<Transition.Applied>(RideMachine.Accept(offered, Driver1, at));

        Assert.Equal(RideStatus.Accepted, applied.State.Status);
        Assert.Null(applied.State.CurrentDriverId);
        Assert.Null(applied.State.OfferDeadline);
        Assert.Equal(RideAction.Accepted, applied.History.Action);
        Assert.Equal(Driver1, applied.History.PreviousDriverId);
        Assert.Null(applied.History.NewDriverId);
        Assert.Equal(RideEventType.Accepted, applied.Event.Type);
        Assert.Equal(RideStatus.Offered, offered.Status);
    }

    [Fact]
    public void U03_accept_at_exactly_thirty_seconds_is_expired()
    {
        var offered = Offered();

        var refused = Assert.IsType<Transition.Refused>(RideMachine.Accept(offered, Driver1, Now.AddSeconds(30)));

        Assert.Equal(RefusalReason.OfferExpired, refused.Reason);
        Assert.Equal(RideStatus.Offered, offered.Status);
    }

    [Fact]
    public void U04_another_driver_cannot_accept()
    {
        var offered = Offered();

        var refused = Assert.IsType<Transition.Refused>(RideMachine.Accept(offered, Driver2, Now.AddSeconds(1)));

        Assert.Equal(RefusalReason.NotOfferedToYou, refused.Reason);
    }

    [Fact]
    public void U05_decline_offers_the_next_driver()
    {
        var offered = Offered();
        var at = Now.AddSeconds(4);

        var applied = Assert.IsType<Transition.Applied>(RideMachine.Decline(offered, Driver1, at));

        Assert.Equal(RideStatus.Offered, applied.State.Status);
        Assert.Equal(1, applied.State.CurrentIndex);
        Assert.Equal(Driver2, applied.State.CurrentDriverId);
        Assert.Equal(at.AddSeconds(30), applied.State.OfferDeadline);
        Assert.Equal(RideAction.Declined, applied.History.Action);
        Assert.Equal(Driver1, applied.History.PreviousDriverId);
        Assert.Equal(Driver2, applied.History.NewDriverId);
        Assert.Equal(RideEventType.Offered, applied.Event.Type);
    }

    [Fact]
    public void U06_declining_the_last_driver_unassigns_the_ride()
    {
        var offered = LastDriver();

        var applied = Assert.IsType<Transition.Applied>(RideMachine.Decline(offered, Driver3, Now.AddSeconds(1)));

        Assert.Equal(RideStatus.Unassigned, applied.State.Status);
        Assert.Null(applied.State.CurrentDriverId);
        Assert.Null(applied.State.OfferDeadline);
        Assert.Equal(RideAction.Declined, applied.History.Action);
        Assert.Equal(Driver3, applied.History.PreviousDriverId);
        Assert.Null(applied.History.NewDriverId);
        Assert.Equal(RideEventType.Unassigned, applied.Event.Type);
    }

    [Fact]
    public void U07_expiry_moves_to_the_next_driver()
    {
        var offered = Offered();
        var at = Now.AddSeconds(30);

        var applied = Assert.IsType<Transition.Applied>(RideMachine.Expire(offered, at));

        Assert.Equal(Driver2, applied.State.CurrentDriverId);
        Assert.Equal(at.AddSeconds(30), applied.State.OfferDeadline);
        Assert.Equal(RideAction.Expired, applied.History.Action);
        Assert.Equal(RideEventType.Offered, applied.Event.Type);
    }

    [Fact]
    public void U08_expiry_of_the_last_offer_unassigns_the_ride()
    {
        var offered = LastDriver();

        var applied = Assert.IsType<Transition.Applied>(RideMachine.Expire(offered, Now.AddSeconds(32)));

        Assert.Equal(RideStatus.Unassigned, applied.State.Status);
        Assert.Equal(RideAction.Expired, applied.History.Action);
        Assert.Equal(RideEventType.Unassigned, applied.Event.Type);
    }

    [Fact]
    public void U09_expiry_before_the_deadline_changes_nothing()
    {
        var offered = Offered();

        var refused = Assert.IsType<Transition.Refused>(RideMachine.Expire(offered, Now.AddSeconds(29)));

        Assert.Equal(RefusalReason.NotDue, refused.Reason);
        Assert.Equal(Driver1, offered.CurrentDriverId);
        Assert.Equal(Now.AddSeconds(30), offered.OfferDeadline);
    }

    [Fact]
    public void U10_accepted_ride_refuses_accept_decline_and_expire()
    {
        var accepted = Assert.IsType<Transition.Applied>(RideMachine.Accept(Offered(), Driver1, Now)).State;

        Assert.Equal(RefusalReason.RideFinal, Refused(RideMachine.Accept(accepted, Driver1, Now)));
        Assert.Equal(RefusalReason.RideFinal, Refused(RideMachine.Decline(accepted, Driver1, Now)));
        Assert.Equal(RefusalReason.RideFinal, Refused(RideMachine.Expire(accepted, Now.AddHours(1))));
        Assert.Equal(RideStatus.Accepted, accepted.Status);
    }

    [Fact]
    public void U11_unassigned_ride_refuses_accept_decline_and_expire()
    {
        var unassigned = Assert.IsType<Transition.Applied>(
            RideMachine.Decline(LastDriver(), Driver3, Now)).State;

        Assert.Equal(RefusalReason.RideFinal, Refused(RideMachine.Accept(unassigned, Driver3, Now)));
        Assert.Equal(RefusalReason.RideFinal, Refused(RideMachine.Decline(unassigned, Driver3, Now)));
        Assert.Equal(RefusalReason.RideFinal, Refused(RideMachine.Expire(unassigned, Now.AddHours(1))));
        Assert.Equal(RideStatus.Unassigned, unassigned.Status);
    }

    [Fact]
    public void U12_wrong_or_late_driver_cannot_decline()
    {
        var offered = Offered();

        var wrong = Assert.IsType<Transition.Refused>(RideMachine.Decline(offered, Stranger, Now.AddSeconds(1)));
        var late = Assert.IsType<Transition.Refused>(RideMachine.Decline(offered, Driver1, Now.AddSeconds(30)));

        Assert.Equal(RefusalReason.NotOfferedToYou, wrong.Reason);
        Assert.Equal(RefusalReason.OfferExpired, late.Reason);
        Assert.Equal(Driver1, offered.CurrentDriverId);
        Assert.Equal(RideStatus.Offered, offered.Status);
    }

    private static RideState Offered()
        => Assert.IsType<Transition.Applied>(RideMachine.Create([Driver1, Driver2, Driver3], Now)).State;

    private static RideState LastDriver()
    {
        var state = Offered();
        state = Assert.IsType<Transition.Applied>(RideMachine.Decline(state, Driver1, Now.AddSeconds(1))).State;
        state = Assert.IsType<Transition.Applied>(RideMachine.Decline(state, Driver2, Now.AddSeconds(2))).State;
        return state;
    }

    private static RefusalReason Refused(Transition transition)
        => Assert.IsType<Transition.Refused>(transition).Reason;
}
