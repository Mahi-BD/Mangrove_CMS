using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Mangrove.Cms.Services;

/// <summary>
/// The HMAC key that signs session tokens. Set <c>Mangrove:Jwt:SigningKey</c> (base64, at least 32 bytes)
/// to share it between servers; otherwise a random key is created once in App_Data/jwt-signing.key.
/// Changing or deleting the key signs everybody out.
/// </summary>
public sealed class JwtSigningKey
{
    public const string Issuer = "mangrove-cms";
    public const string Audience = "mangrove-cms";

    public SymmetricSecurityKey Key { get; }

    public JwtSigningKey(byte[] key)
    {
        if (key.Length < 32) throw new InvalidOperationException("The JWT signing key must be at least 32 bytes.");
        Key = new SymmetricSecurityKey(key) { KeyId = Convert.ToHexString(SHA256.HashData(key))[..16].ToLowerInvariant() };
    }

    public static JwtSigningKey Load(IConfiguration config, string dataDir)
    {
        var configured = config["Mangrove:Jwt:SigningKey"];
        if (!string.IsNullOrWhiteSpace(configured)) return new JwtSigningKey(Convert.FromBase64String(configured.Trim()));

        var path = Path.Combine(dataDir, "jwt-signing.key");
        if (File.Exists(path)) return new JwtSigningKey(Convert.FromBase64String(File.ReadAllText(path).Trim()));

        var key = RandomNumberGenerator.GetBytes(64);
        File.WriteAllText(path, Convert.ToBase64String(key));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return new JwtSigningKey(key);
    }
}

/// <summary>
/// Stores the sign-in cookie as a signed JWT (HS256) instead of an opaque Data Protection blob.
/// The cookie handler keeps doing everything else: sliding expiry, the security-stamp check, sign-out.
/// The token is signed, not encrypted, so it holds no secrets (sub, name, email, role, security stamp, website).
/// </summary>
public sealed class JwtTicketFormat : ISecureDataFormat<AuthenticationTicket>
{
    private const string PropsClaim = "mgr_props";
    private const string SchemeClaim = "mgr_scheme";
    private static readonly HashSet<string> Reserved =
        new(StringComparer.Ordinal) { "iss", "aud", "exp", "nbf", "iat", "jti", PropsClaim, SchemeClaim };

    // Standard short JWT claim names on the wire; .NET claim types inside the app.
    private static readonly Dictionary<string, string> Outbound = new()
    {
        [ClaimTypes.NameIdentifier] = "sub",
        [ClaimTypes.Name] = "name",
        [ClaimTypes.GivenName] = "given_name",
        [ClaimTypes.Email] = "email",
        [ClaimTypes.Role] = "role",
        [ClaimsExtensions.StampClaim] = "stamp",
        [ClaimsExtensions.SiteClaim] = "site",
    };
    private static readonly Dictionary<string, string> Inbound = Outbound.ToDictionary(kv => kv.Value, kv => kv.Key);

    private readonly JwtSigningKey _key;
    private readonly ILogger<JwtTicketFormat> _log;
    private readonly JsonWebTokenHandler _handler = new() { MapInboundClaims = false, SetDefaultTimesOnTokenCreation = false };

    public JwtTicketFormat(JwtSigningKey key, ILogger<JwtTicketFormat> log)
    {
        _key = key;
        _log = log;
    }

    public string Protect(AuthenticationTicket data) => Protect(data, null);

    public string Protect(AuthenticationTicket data, string? purpose)
    {
        var now = DateTime.UtcNow;
        var issued = data.Properties.IssuedUtc?.UtcDateTime ?? now;
        var expires = data.Properties.ExpiresUtc?.UtcDateTime ?? now.AddDays(14);

        var claims = new Dictionary<string, object>();
        foreach (var c in data.Principal.Claims)
        {
            var type = Outbound.TryGetValue(c.Type, out var shortName) ? shortName : c.Type;
            if (Reserved.Contains(type)) continue;
            // Same claim type more than once (e.g. several roles) becomes a JSON array.
            if (claims.TryGetValue(type, out var existing))
                claims[type] = existing is List<string> list ? Append(list, c.Value) : new List<string> { (string)existing, c.Value };
            else
                claims[type] = c.Value;
        }
        claims[SchemeClaim] = data.AuthenticationScheme;
        // Cookie bookkeeping (persistent flag, last security-stamp check, …) travels with the token.
        var items = data.Properties.Items
            .Where(kv => kv.Value != null && kv.Key is not ".issued" and not ".expires")
            .ToDictionary(kv => kv.Key, kv => kv.Value!);
        if (items.Count > 0) claims[PropsClaim] = JsonSerializer.Serialize(items);

        return _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = JwtSigningKey.Issuer,
            Audience = JwtSigningKey.Audience,
            IssuedAt = issued,
            NotBefore = issued.AddMinutes(-5),
            Expires = expires,
            Claims = claims,
            SigningCredentials = new SigningCredentials(_key.Key, SecurityAlgorithms.HmacSha256),
        });
    }

    public AuthenticationTicket? Unprotect(string? protectedText) => Unprotect(protectedText, null);

    public AuthenticationTicket? Unprotect(string? protectedText, string? purpose)
    {
        if (string.IsNullOrEmpty(protectedText)) return null;

        var result = _handler.ValidateTokenAsync(protectedText, new TokenValidationParameters
        {
            ValidIssuer = JwtSigningKey.Issuer,
            ValidAudience = JwtSigningKey.Audience,
            IssuerSigningKey = _key.Key,
            ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
        }).GetAwaiter().GetResult();

        if (!result.IsValid)
        {
            // An old-format cookie or an expired/tampered token: treat the visitor as signed out.
            _log.LogDebug(result.Exception, "Rejected session token");
            return null;
        }

        var token = (JsonWebToken)result.SecurityToken;
        var scheme = token.TryGetPayloadValue<string>(SchemeClaim, out var s) ? s : "Cookies";

        var identity = new ClaimsIdentity(scheme, ClaimTypes.Name, ClaimTypes.Role);
        foreach (var c in token.Claims)
            if (!Reserved.Contains(c.Type))
                identity.AddClaim(new Claim(Inbound.TryGetValue(c.Type, out var longName) ? longName : c.Type, c.Value));

        var props = new AuthenticationProperties();
        if (token.TryGetPayloadValue<string>(PropsClaim, out var json) && !string.IsNullOrEmpty(json))
        {
            var items = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (items != null) foreach (var kv in items) props.Items[kv.Key] = kv.Value;
        }
        props.IssuedUtc = new DateTimeOffset(token.IssuedAt, TimeSpan.Zero);
        props.ExpiresUtc = new DateTimeOffset(token.ValidTo, TimeSpan.Zero);

        return new AuthenticationTicket(new ClaimsPrincipal(identity), props, scheme);
    }

    private static List<string> Append(List<string> list, string value)
    {
        list.Add(value);
        return list;
    }
}
