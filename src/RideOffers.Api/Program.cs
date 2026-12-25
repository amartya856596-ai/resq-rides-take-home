using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using RideOffers.Api.Api;
using RideOffers.Api.Auth;
using RideOffers.Api.Data;
using RideOffers.Api.Services;
using RideOffers.Api.Workers;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(sp => new ConnectionFactory(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<RideService>();
builder.Services.AddSingleton<IOutboxSink, LogOutboxSink>();
builder.Services.AddSingleton<ExpiryWorker>();
builder.Services.AddSingleton<OutboxRelay>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ExpiryWorker>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxRelay>());
builder.Services.AddSingleton<TokenService>();

var auth = builder.Configuration.GetSection("Auth");
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // Keep claim names as minted ("role", "tenant_id", "driver_id") instead of
        // letting the handler rewrite "role" to the XML schema claim type.
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(auth["Key"]
                    ?? throw new InvalidOperationException("Auth:Key is required."))),
            ValidateIssuer = true,
            ValidIssuer = auth["Issuer"],
            ValidateAudience = true,
            ValidAudience = auth["Audience"],
            ValidateLifetime = true
        };
        options.Events = new JwtBearerEvents
        {
            OnChallenge = async context =>
            {
                context.HandleResponse();
                context.Response.StatusCode = 401;
                context.Response.ContentType = "application/problem+json";
                await context.Response.WriteAsync(
                    """{"type":"about:blank","title":"Unauthorized","status":401}""");
            }
        };
    });
builder.Services.AddAuthorization();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.OpenApiSecurityScheme
    {
        Type = Microsoft.OpenApi.SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = Microsoft.OpenApi.ParameterLocation.Header
    });
    options.AddSecurityRequirement(document => new Microsoft.OpenApi.OpenApiSecurityRequirement
    {
        [new Microsoft.OpenApi.OpenApiSecuritySchemeReference("Bearer", document, null)] = []
    });
});

var app = builder.Build();

var adminConnection = app.Configuration.GetConnectionString("Admin")
    ?? throw new InvalidOperationException("ConnectionStrings:Admin is required for migrations.");
await MigrationRunner.ApplyAsync(adminConnection, app.Lifetime.ApplicationStopping);

// Last-resort handler: never leak stack traces or SQL to clients.
app.Use(async (ctx, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        var logger = ctx.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Unhandled");
        logger.LogError(ex, "Unhandled exception for {Method} {Path}",
            ctx.Request.Method, ctx.Request.Path);
        if (!ctx.Response.HasStarted)
        {
            ctx.Response.StatusCode = 500;
            ctx.Response.ContentType = "application/problem+json";
            await ctx.Response.WriteAsync(
                """{"type":"about:blank","title":"Internal Server Error","status":500}""");
        }
    }
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseAuthentication();
app.UseAuthorization();

// ----------------------------- endpoints -----------------------------

app.MapPost("/v1/rides", async (HttpContext ctx, RideService rides) =>
{
    if (!EndpointHelpers.TryGetCaller(ctx, out var tenantId, out var role, out _))
    {
        return Results.Unauthorized();
    }
    if (role != ClaimNames.Operator)
    {
        return await EndpointHelpers.WriteProblem(ctx, 403, "Forbidden", "Only operators can create rides.");
    }
    if (!EndpointHelpers.TryGetIdempotencyKey(ctx, out var key))
    {
        return await EndpointHelpers.WriteProblem(ctx, 400, "Bad Request",
            "The Idempotency-Key header is required.");
    }

    var (body, raw) = await EndpointHelpers.ReadBodyAsync<CreateRideRequest>(ctx);
    if (body is null)
    {
        return await EndpointHelpers.WriteProblem(ctx, 400, "Bad Request", "Request body is not valid JSON.");
    }
    if (string.IsNullOrWhiteSpace(body.BookingRef) || body.BookingRef.Length > 100)
    {
        return await EndpointHelpers.WriteProblem(ctx, 400, "Bad Request",
            "bookingRef is required and must be at most 100 characters.");
    }
    if (body.DriverIds is not { Count: >= 1 and <= 5 })
    {
        return await EndpointHelpers.WriteProblem(ctx, 400, "Bad Request",
            "driverIds must contain between 1 and 5 driver ids.");
    }

    var hash = EndpointHelpers.RequestHash(ctx, tenantId, role, null, raw);
    RideService.CommandResult result;
    try
    {
        result = await rides.CreateRideAsync(tenantId, body.BookingRef.Trim(),
            body.DriverIds, key, hash, ctx.RequestAborted);
    }
    catch (Npgsql.PostgresException ex) when (ex.SqlState == "23505")
    {
        return await EndpointHelpers.WriteProblem(ctx, 409, "Conflict",
            "A ride with this bookingRef already exists for your tenant.");
    }
    return await EndpointHelpers.WriteResult(ctx, result);
}).RequireAuthorization();

app.MapGet("/v1/rides/{id:guid}", async (Guid id, HttpContext ctx, RideService rides) =>
{
    if (!EndpointHelpers.TryGetCaller(ctx, out var tenantId, out _, out _))
    {
        return Results.Unauthorized();
    }

    var ride = await rides.GetRideAsync(tenantId, id, ctx.RequestAborted);
    if (ride is null)
    {
        return await EndpointHelpers.WriteProblem(ctx, 404, "Ride not found", "No ride with this id exists in your tenant.");
    }

    ctx.Response.StatusCode = 200;
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync(JsonSerializer.Serialize(ride, EndpointHelpers.JsonOptions));
    return Results.Empty;
}).RequireAuthorization();

app.MapPost("/v1/rides/{id:guid}/accept", (Guid id, HttpContext ctx, RideService rides) =>
    EndpointHelpers.RespondToOffer(ctx, rides, id, accept: true)).RequireAuthorization();

app.MapPost("/v1/rides/{id:guid}/decline", (Guid id, HttpContext ctx, RideService rides) =>
    EndpointHelpers.RespondToOffer(ctx, rides, id, accept: false)).RequireAuthorization();

// Development-only helper to mint test tokens. Never enabled outside Development.
if (app.Environment.IsDevelopment())
{
    app.MapPost("/dev/token", MintToken);
}

static IResult MintToken(MintTokenRequest request, TokenService tokens, TimeProvider time)
{
    var kind = request.Kind?.ToLowerInvariant();
    if (kind is not (ClaimNames.Operator or ClaimNames.Driver) || request.TenantId is null)
    {
        return Results.Problem(statusCode: 400, title: "Bad Request",
            detail: "kind must be 'operator' or 'driver' and tenantId is required.");
    }
    if (kind == ClaimNames.Driver && request.DriverId is null)
    {
        return Results.Problem(statusCode: 400, title: "Bad Request",
            detail: "driverId is required for a driver token.");
    }

    var now = time.GetUtcNow();
    var token = tokens.CreateToken(kind, request.TenantId.Value,
        kind == ClaimNames.Driver ? request.DriverId : null, now);
    return Results.Ok(new MintTokenResponse(token, "Bearer", 8 * 3600, now.AddHours(8)));
}

app.Run();

public partial class Program;

// ----------------------------- helpers -----------------------------

internal static class EndpointHelpers
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static bool TryGetCaller(
        HttpContext ctx, out Guid tenantId, out string? role, out Guid? driverId)
    {
        tenantId = default;
        driverId = null;
        role = ctx.User.FindFirstValue(ClaimNames.Role);
        if (role is null
            || !Guid.TryParse(ctx.User.FindFirstValue(ClaimNames.TenantId), out tenantId))
        {
            return false;
        }

        var driverClaim = ctx.User.FindFirstValue(ClaimNames.DriverId);
        if (driverClaim is null)
        {
            return true;
        }
        if (!Guid.TryParse(driverClaim, out var parsed))
        {
            return false;
        }
        driverId = parsed;
        return true;
    }

    internal static async Task<(T? Body, string Raw)> ReadBodyAsync<T>(HttpContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.Body, leaveOpen: true);
        var raw = await reader.ReadToEndAsync(ctx.RequestAborted);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (default, raw);
        }
        try
        {
            return (JsonSerializer.Deserialize<T>(raw, JsonOptions), raw);
        }
        catch (JsonException)
        {
            return (default, raw);
        }
    }

    internal static bool TryGetIdempotencyKey(HttpContext ctx, out string key)
    {
        key = ctx.Request.Headers["Idempotency-Key"].ToString();
        return !string.IsNullOrWhiteSpace(key) && key.Length <= 200;
    }

    internal static string RequestHash(
        HttpContext ctx, Guid tenantId, string role, Guid? driverId, string rawBody)
    {
        var caller = $"{tenantId}|{role}|{driverId}";
        var input = $"{ctx.Request.Method}\n{ctx.Request.Path}\n{caller}\n{rawBody}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    internal static async Task<IResult> WriteResult(HttpContext ctx, RideService.CommandResult result)
    {
        ctx.Response.StatusCode = result.StatusCode;
        ctx.Response.ContentType = result.ContentType;
        await ctx.Response.WriteAsync(result.Body, ctx.RequestAborted);
        return Results.Empty;
    }

    internal static async Task<IResult> WriteProblem(
        HttpContext ctx, int status, string title, string detail)
    {
        var result = RideService.CommandResult.Problem(status, title, detail);
        return await WriteResult(ctx, result);
    }

    internal static async Task<IResult> RespondToOffer(
        HttpContext ctx, RideService rides, Guid rideId, bool accept)
    {
        if (!TryGetCaller(ctx, out var tenantId, out var role, out var driverId))
        {
            return Results.Unauthorized();
        }
        if (role != ClaimNames.Driver || driverId is null)
        {
            return await WriteProblem(ctx, 403, "Forbidden",
                "Only drivers can accept or decline ride offers.");
        }
        if (!TryGetIdempotencyKey(ctx, out var key))
        {
            return await WriteProblem(ctx, 400, "Bad Request",
                "The Idempotency-Key header is required.");
        }

        var (_, raw) = await ReadBodyAsync<object>(ctx);
        var hash = RequestHash(ctx, tenantId, role, driverId, raw);
        var result = accept
            ? await rides.AcceptAsync(tenantId, driverId.Value, rideId, key, hash, ctx.RequestAborted)
            : await rides.DeclineAsync(tenantId, driverId.Value, rideId, key, hash, ctx.RequestAborted);
        return await WriteResult(ctx, result);
    }
}
