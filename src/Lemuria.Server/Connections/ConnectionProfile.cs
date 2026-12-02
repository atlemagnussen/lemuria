namespace Lemuria.Server.Connections;

public static class AuthTypes
{
    /// <summary>SQL login: Username + Password.</summary>
    public const string Sql = "sql";
    /// <summary>Microsoft Entra ID user, signed in with the device code flow. Username = the account (UPN). No password.</summary>
    public const string Entra = "entra";
    /// <summary>Microsoft Entra ID service principal. Username = application (client) ID, Password = client secret.</summary>
    public const string EntraServicePrincipal = "entra-sp";

    public static bool IsEntra(string authType) => authType is Entra or EntraServicePrincipal;
}

/// <summary>A saved database connection. Password is stored encrypted (Data Protection).</summary>
public sealed class ConnectionProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    /// <summary>Folder in the connection tree, e.g. "Dev" or "Prod". Null = no group.</summary>
    public string? Group { get; set; }
    /// <summary>Production database: the UI marks its tree node and query tabs in red.</summary>
    public bool Production { get; set; }
    /// <summary>Provider key, e.g. "sqlserver" (later "postgres").</summary>
    public string Provider { get; set; } = "sqlserver";
    public string Host { get; set; } = "";
    public int? Port { get; set; }
    public string? Database { get; set; }
    /// <summary>One of <see cref="AuthTypes"/>. Username/password mean different things per type (see there).</summary>
    public string AuthType { get; set; } = "sql";
    public string? Username { get; set; }
    public string? ProtectedPassword { get; set; }
    public bool Encrypt { get; set; } = true;
    public bool TrustServerCertificate { get; set; }
}

/// <summary>Connection as exposed over the API — never includes the password.</summary>
public sealed record ConnectionDto(
    Guid Id,
    string Name,
    string? Group,
    bool Production,
    string Provider,
    string Host,
    int? Port,
    string? Database,
    string AuthType,
    string? Username,
    bool HasPassword,
    bool Encrypt,
    bool TrustServerCertificate)
{
    public static ConnectionDto From(ConnectionProfile p) => new(
        p.Id, p.Name, p.Group, p.Production, p.Provider, p.Host, p.Port, p.Database, p.AuthType, p.Username,
        !string.IsNullOrEmpty(p.ProtectedPassword), p.Encrypt, p.TrustServerCertificate);
}

/// <summary>Create/update/test payload. A null password on update keeps the stored one.</summary>
public sealed record ConnectionInput(
    Guid? Id,
    string Name,
    string? Group,
    bool Production,
    string Provider,
    string Host,
    int? Port,
    string? Database,
    string AuthType,
    string? Username,
    string? Password,
    bool Encrypt,
    bool TrustServerCertificate);

/// <summary>Fully resolved connection info handed to providers (plain-text password, in memory only).</summary>
public sealed record ResolvedConnection(
    string Provider,
    string Host,
    int? Port,
    string? Database,
    string AuthType,
    string? Username,
    string? Password,
    bool Encrypt,
    bool TrustServerCertificate);
