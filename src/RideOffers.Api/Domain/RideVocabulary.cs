namespace RideOffers.Api.Domain;

public static class RideStatus
{
    public const string Offered = "Offered";
    public const string Accepted = "Accepted";
    public const string Unassigned = "Unassigned";
}

public static class RideAction
{
    public const string Created = "Created";
    public const string Accepted = "Accepted";
    public const string Declined = "Declined";
    public const string Expired = "Expired";
}

public static class RideEventType
{
    public const string Offered = "ride.offered";
    public const string Accepted = "ride.accepted";
    public const string Unassigned = "ride.unassigned";
}

public enum RefusalReason
{
    NotOfferedToYou,
    OfferExpired,
    RideFinal,
    NotDue
}
