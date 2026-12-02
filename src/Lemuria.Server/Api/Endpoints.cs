using System.Data.Common;
using Microsoft.Identity.Client;
using Lemuria.Server.Auth;
using Lemuria.Server.Connections;
using Lemuria.Server.Providers;
using Lemuria.Server.Query;

namespace Lemuria.Server.Api;

public static class Endpoints
{
    public static void MapLemuriaApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").AddEndpointFilter(EntraErrors);

        api.MapGet("/providers", (ProviderRegistry registry) =>
            registry.All.Select(p => new { p.Key, p.DisplayName, p.DefaultPort }));

        var connections = api.MapGroup("/connections");

        connections.MapGet("/", async (ConnectionStore store, CancellationToken ct) =>
            (await store.ListAsync(ct)).Select(ConnectionDto.From));

        connections.MapPost("/", async (ConnectionInput input, ConnectionStore store, CancellationToken ct) =>
        {
            if (Validate(input) is { } problem) return problem;
            var saved = await store.SaveAsync(input with { Id = null }, ct);
            return Results.Ok(ConnectionDto.From(saved));
        });

        connections.MapPut("/{id:guid}", async (Guid id, ConnectionInput input, ConnectionStore store, QueryService query, CancellationToken ct) =>
        {
            if (Validate(input) is { } problem) return problem;
            if (await store.GetAsync(id, ct) is null) return Results.NotFound();
            query.Disconnect(id); // sessions opened with the old settings
            var saved = await store.SaveAsync(input with { Id = id }, ct);
            return Results.Ok(ConnectionDto.From(saved));
        });

        connections.MapDelete("/{id:guid}", async (Guid id, ConnectionStore store, QueryService query, CancellationToken ct) =>
        {
            query.Disconnect(id);
            return await store.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound();
        });

        connections.MapPost("/{id:guid}/disconnect", (Guid id, QueryService query) =>
        {
            query.Disconnect(id);
            return Results.NoContent();
        });

        connections.MapPost("/test", async (ConnectionInput input, ConnectionStore store, QueryService query, CancellationToken ct) =>
        {
            if (Validate(input) is { } problem) return problem;
            try
            {
                var (_, conn) = await query.OpenAsync(await store.ResolveAsync(input, ct), ct);
                await using var _ = conn;
                return Results.Ok(new { ok = true, serverVersion = conn.ServerVersion });
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException or NotSupportedException or MsalException)
            {
                return Results.Ok(new { ok = false, error = ex.Message });
            }
        });

        connections.MapGet("/{id:guid}/databases", async (Guid id, QueryService query, CancellationToken ct) =>
            await WithConnection(() => query.OpenForCatalogAsync(id, ct), (p, c) => p.GetDatabasesAsync(c, ct)));

        connections.MapGet("/{id:guid}/schema", async (Guid id, string? database, QueryService query, CancellationToken ct) =>
            await WithConnection(() => query.OpenAsync(id, database, ct), (p, c) => p.GetSchemaAsync(c, ct)));

        // Query string, not path segments: object names may contain '/' or '.'.
        connections.MapGet("/{id:guid}/object-details",
            async (Guid id, string? database, string schema, string name, QueryService query, CancellationToken ct) =>
                await WithConnection(() => query.OpenAsync(id, database, ct), (p, c) => p.GetObjectDetailsAsync(c, schema, name, ct)));

        // Device code sign-in for Entra ID user accounts. The client starts it when an API call returns 401
        // with signIn details, shows the code, and polls until the flow is done.
        var deviceCode = api.MapGroup("/entra/device-code");
        deviceCode.MapPost("/", async (DeviceCodeRequest request, EntraTokenService entra) =>
        {
            if (string.IsNullOrWhiteSpace(request.Username)) return Results.BadRequest(new { error = "Username is required." });
            try { return Results.Ok(await entra.StartDeviceCodeAsync(request.Username.Trim(), request.Tenant)); }
            catch (TimeoutException) { return Results.Problem("Microsoft Entra ID did not answer in time.", statusCode: StatusCodes.Status504GatewayTimeout); }
        });
        deviceCode.MapGet("/{id}", (string id, EntraTokenService entra) =>
            entra.GetFlow(id) is { } flow ? Results.Ok(flow) : Results.NotFound());
        deviceCode.MapDelete("/{id}", (string id, EntraTokenService entra) =>
            entra.CancelFlow(id) ? Results.NoContent() : Results.NotFound());

        api.MapPost("/query", async (QueryRequest request, QueryService query, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Sql)) return Results.BadRequest(new { error = "SQL is empty." });
            try
            {
                return Results.Ok(await query.ExecuteAsync(request, ct));
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (DbException ex)
            {
                // Connection-level failures (login failed, server unreachable, ...)
                return Results.Ok(new QueryResponse([], [], 0, 0, new QueryError(ex.Message, null, null), Connected: false));
            }
        });
    }

    private static async Task<IResult> WithConnection<T>(
        Func<Task<(IDbProvider Provider, DbConnection Connection)>> open,
        Func<IDbProvider, DbConnection, Task<T>> action)
    {
        try
        {
            var (provider, conn) = await open();
            await using var _ = conn;
            return Results.Ok(await action(provider, conn));
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (DbException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>
    /// Entra failures, wherever they happen: a needed sign-in is 401 with the account and tenant to sign in
    /// to (the client then runs the device code flow and retries); other MSAL errors are 502 with Entra's message.
    /// </summary>
    private static async ValueTask<object?> EntraErrors(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (EntraSignInRequiredException ex)
        {
            return Results.Json(new { error = ex.Message, signIn = new { username = ex.Username, tenant = ex.Tenant } },
                statusCode: StatusCodes.Status401Unauthorized);
        }
        catch (MsalException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static IResult? Validate(ConnectionInput input)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(input.Name)) errors["name"] = ["Name is required."];
        if (string.IsNullOrWhiteSpace(input.Host)) errors["host"] = ["Host is required."];
        switch (input.AuthType)
        {
            case AuthTypes.Sql or AuthTypes.Entra or AuthTypes.EntraServicePrincipal:
                if (string.IsNullOrWhiteSpace(input.Username))
                    errors["username"] = [input.AuthType == AuthTypes.EntraServicePrincipal ? "Client ID is required." : "Username is required."];
                break;
            default:
                errors["authType"] = [$"Unknown authentication '{input.AuthType}'."];
                break;
        }
        if (AuthTypes.IsEntra(input.AuthType) && input.Provider != "sqlserver")
            errors["authType"] = ["Entra ID authentication is only supported for SQL Server."];
        return errors.Count > 0 ? Results.ValidationProblem(errors) : null;
    }
}

public sealed record DeviceCodeRequest(string Username, string? Tenant);
