using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Identity.Client;
using Lemuria.Server.Connections;

namespace Lemuria.Server.Auth;

/// <summary>
/// The signed-in Entra account has no usable token: the user must sign in (device code) first.
/// Tenant is the server's tenant, so the sign-in goes to the tenant that issues the token.
/// </summary>
public sealed class EntraSignInRequiredException(string username, string? tenant, string message) : Exception(message)
{
    public string Username { get; } = username;
    public string? Tenant { get; } = tenant;
}

public sealed record DeviceCodeFlowDto(string Id, string State, string? UserCode, string? VerificationUri, string? Username, string? Error);

/// <summary>
/// Gets Microsoft Entra ID tokens for database connections with MSAL.
/// User accounts sign in with the device code flow, because the server (often a container) cannot open
/// a browser for the user. MSAL caches the refresh tokens in a file encrypted with Data Protection,
/// so a sign-in survives restarts. Lemuria is single-user: every request uses the same cache.
/// </summary>
public sealed class EntraTokenService
{
    // The public client SqlClient itself uses for ActiveDirectoryInteractive/DeviceCodeFlow. No app registration needed.
    private const string DefaultClientId = "2fd908ad-0664-4344-b9be-cd3e8b574c38";
    private const string SqlScope = "https://database.windows.net//.default";

    private readonly IPublicClientApplication _public;
    private readonly ConcurrentDictionary<string, IConfidentialClientApplication> _confidential = new();
    private readonly ConcurrentDictionary<string, DeviceCodeFlow> _flows = new();
    private readonly ConcurrentDictionary<string, Exception> _failures = new();
    private readonly ILogger<EntraTokenService> _logger;

    public EntraTokenService(AppPaths paths, IDataProtectionProvider dataProtection, IConfiguration config, ILogger<EntraTokenService> logger)
    {
        _logger = logger;
        _public = PublicClientApplicationBuilder
            .Create(config["Lemuria:Entra:ClientId"] ?? DefaultClientId)
            .WithAuthority(AzureCloudInstance.AzurePublic, "organizations")
            .Build();
        new ProtectedFileCache(Path.Combine(paths.DataDirectory, "entra-token-cache.bin"),
            dataProtection.CreateProtector("Lemuria.Entra.TokenCache.v1")).Bind(_public.UserTokenCache);
    }

    /// <summary>
    /// Token callback for SqlClient (SqlConnection.AccessTokenCallback). SqlClient keys its connection
    /// pool on the callback instance, so callers must reuse one callback per account (see SqlServerProvider).
    /// </summary>
    /// <remarks>
    /// SqlClient catches exceptions from the callback and throws a SqlException that keeps only the message
    /// ("API violation; provider threw unexpected exception ..."), with no InnerException. So a failure is also
    /// recorded here, and the caller gets it back with <see cref="TakeFailure"/> after the open fails.
    /// </remarks>
    public async Task<(string Token, DateTimeOffset ExpiresOn)> GetTokenAsync(
        ResolvedConnection c, string resource, string authority, CancellationToken ct)
    {
        var key = IdentityKey(c);
        _failures.TryRemove(key, out _);
        try
        {
            return await AcquireAsync(c, resource, authority, ct);
        }
        catch (Exception ex) when (ex is EntraSignInRequiredException or MsalException)
        {
            _failures[key] = ex;
            throw;
        }
    }

    /// <summary>The Entra failure behind a failed open for this identity, if any. Removes it.</summary>
    public Exception? TakeFailure(ResolvedConnection c) => _failures.TryRemove(IdentityKey(c), out var ex) ? ex : null;

    private static string IdentityKey(ResolvedConnection c) => $"{c.AuthType}|{c.Username}|{Hash(c.Password ?? "")}";

    private async Task<(string Token, DateTimeOffset ExpiresOn)> AcquireAsync(
        ResolvedConnection c, string resource, string authority, CancellationToken ct)
    {
        // SqlClient's convention: "https://database.windows.net/" + "/.default" (the double slash is correct).
        string[] scopes = [resource.EndsWith("/.default") ? resource : resource + "/.default"];
        var tenant = TenantOf(authority);

        AuthenticationResult result;
        switch (c.AuthType)
        {
            case AuthTypes.Entra:
                var account = await FindAccountAsync(c.Username!);
                if (account is null)
                    throw new EntraSignInRequiredException(c.Username!, tenant, $"Sign in to Microsoft Entra ID as {c.Username}.");
                try
                {
                    var silent = _public.AcquireTokenSilent(scopes, account);
                    if (tenant is not null) silent = silent.WithTenantId(tenant);
                    result = await silent.ExecuteAsync(ct);
                }
                catch (MsalUiRequiredException ex)
                {
                    throw new EntraSignInRequiredException(c.Username!, tenant, $"Your Entra ID sign-in for {c.Username} has expired or needs MFA. Sign in again. ({ex.Message})");
                }
                break;

            case AuthTypes.EntraServicePrincipal:
                var app = _confidential.GetOrAdd(
                    $"{tenant}|{c.Username}|{Hash(c.Password ?? "")}",
                    _ => ConfidentialClientApplicationBuilder.Create(c.Username)
                        .WithClientSecret(c.Password ?? "")
                        .WithAuthority(AzureCloudInstance.AzurePublic, tenant ?? throw new InvalidOperationException("The server did not send its Entra tenant."))
                        .Build());
                result = await app.AcquireTokenForClient(scopes).ExecuteAsync(ct);
                break;

            default:
                throw new NotSupportedException($"Authentication '{c.AuthType}' does not use Entra ID.");
        }
        return (result.AccessToken, result.ExpiresOn);
    }

    /// <summary>
    /// Start a device code sign-in, or join the one already running for the same account and tenant
    /// (the UI fires several requests at once, and each can ask for a sign-in).
    /// Returns when Entra has issued the code, or fails if Entra refuses the flow (e.g. Conditional Access).
    /// </summary>
    public async Task<DeviceCodeFlowDto> StartDeviceCodeAsync(string username, string? tenant)
    {
        var key = $"{username.ToLowerInvariant()}|{tenant}";
        foreach (var f in _flows.Values)
            if (f.Key == key && f.State == "pending" && f.ExpiresOn > DateTimeOffset.UtcNow.AddSeconds(30))
                return await f.CodeIssued.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var flow = new DeviceCodeFlow(Guid.NewGuid().ToString("N"), key, username);
        _flows[flow.Id] = flow;

        var builder = _public.AcquireTokenWithDeviceCode([SqlScope], code =>
        {
            flow.UserCode = code.UserCode;
            flow.VerificationUri = code.VerificationUrl;
            flow.ExpiresOn = code.ExpiresOn;
            flow.CodeIssued.TrySetResult(flow.ToDto());
            return Task.CompletedTask;
        });
        if (tenant is not null) builder = builder.WithTenantId(tenant);

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await builder.ExecuteAsync(flow.Cancel.Token);
                if (string.Equals(result.Account.Username, username, StringComparison.OrdinalIgnoreCase))
                    flow.State = "done";
                else
                {
                    flow.State = "error";
                    flow.Error = $"You signed in as {result.Account.Username}, but the connection uses {username}.";
                }
            }
            catch (OperationCanceledException)
            {
                flow.State = "cancelled";
            }
            catch (MsalException ex)
            {
                _logger.LogWarning(ex, "Entra device code sign-in failed");
                flow.State = "error";
                flow.Error = ex.Message;
            }
            flow.CodeIssued.TrySetResult(flow.ToDto()); // failed before a code was issued
            flow.Cancel.Dispose();
            _ = Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ => _flows.TryRemove(flow.Id, out DeviceCodeFlow? _));
        });

        return await flow.CodeIssued.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public DeviceCodeFlowDto? GetFlow(string id) => _flows.TryGetValue(id, out var f) ? f.ToDto() : null;

    public bool CancelFlow(string id)
    {
        if (!_flows.TryGetValue(id, out var f)) return false;
        if (f.State == "pending") f.Cancel.Cancel();
        return true;
    }

    private async Task<IAccount?> FindAccountAsync(string username) =>
        (await _public.GetAccountsAsync()).FirstOrDefault(a => string.Equals(a.Username, username, StringComparison.OrdinalIgnoreCase));

    /// <summary>"https://login.microsoftonline.com/{tenant}/" (as sent by the server) → "{tenant}".</summary>
    private static string? TenantOf(string authority) =>
        Uri.TryCreate(authority, UriKind.Absolute, out var uri) && uri.Segments.Length > 1
            ? uri.Segments[1].TrimEnd('/') is { Length: > 0 } t and not "common" and not "organizations" ? t : null
            : null;

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    private sealed class DeviceCodeFlow(string id, string key, string username)
    {
        public string Id { get; } = id;
        public string Key { get; } = key;
        public volatile string State = "pending";
        public string? UserCode, VerificationUri, Error;
        public DateTimeOffset ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(15);
        public CancellationTokenSource Cancel { get; } = new(TimeSpan.FromMinutes(20));
        public TaskCompletionSource<DeviceCodeFlowDto> CodeIssued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DeviceCodeFlowDto ToDto() => new(Id, State, UserCode, VerificationUri, username, Error);
    }

    /// <summary>MSAL token cache persisted to one file, encrypted with Data Protection.</summary>
    private sealed class ProtectedFileCache(string file, IDataProtector protector)
    {
        private readonly Lock _lock = new();

        public void Bind(ITokenCache cache)
        {
            cache.SetBeforeAccess(args =>
            {
                lock (_lock)
                {
                    if (!File.Exists(file)) return;
                    try { args.TokenCache.DeserializeMsalV3(protector.Unprotect(File.ReadAllBytes(file))); }
                    catch (CryptographicException) { /* keys lost: start with an empty cache, the user signs in again */ }
                }
            });
            cache.SetAfterAccess(args =>
            {
                if (!args.HasStateChanged) return;
                lock (_lock)
                {
                    var tmp = file + ".tmp";
                    File.WriteAllBytes(tmp, protector.Protect(args.TokenCache.SerializeMsalV3()));
                    File.Move(tmp, file, overwrite: true);
                }
            });
        }
    }
}
