namespace RideOffers.Api.Api;

public sealed record CreateRideRequest(string? BookingRef, IReadOnlyList<Guid>? DriverIds);

public sealed record MintTokenRequest(string? Kind, Guid? TenantId, Guid? DriverId);

public sealed record MintTokenResponse(
    string AccessToken,
    string TokenType,
    int ExpiresIn,
    DateTimeOffset ExpiresAt);

public sealed record DriverResponse(int Position, Guid DriverId);

public sealed record HistoryResponse(
    string Action,
    string Status,
    Guid? PreviousDriverId,
    Guid? NewDriverId,
    DateTimeOffset OccurredAt);

public sealed record RideResponse(
    Guid Id,
    string BookingRef,
    string Status,
    int CurrentIndex,
    Guid? CurrentDriverId,
    DateTimeOffset? OfferDeadline,
    DateTimeOffset CreatedAt,
    IReadOnlyList<DriverResponse> Drivers,
    IReadOnlyList<HistoryResponse> History);
