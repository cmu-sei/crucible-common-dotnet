// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Crucible.Common.Testing;

/// <summary>The options of <see cref="TestAuthHandler"/>, set by <c>AddTestAuthentication</c>.</summary>
public sealed class TestAuthHandlerOptions : AuthenticationSchemeOptions
{
    /// <summary>The <c>iss</c> claim every identity carries. Null means none.</summary>
    public string? Issuer { get; set; }

    /// <summary>
    /// Read the user from <c>Authorization: Bearer &lt;user id&gt;</c> when <see cref="TestAuthHandler.UserHeader"/>
    /// is absent: for the code paths that promote a <c>?bearer=</c> or <c>access_token</c> query parameter
    /// into that header (SignalR connections).
    /// </summary>
    public bool UserFromBearer { get; set; }

    /// <summary>
    /// Fail a request whose <see cref="TestAuthHandler.UserHeader"/> is not a Guid. On by default: every
    /// Crucible API's user ids are Guids, and a typo then fails loudly rather than reaching a 403.
    /// </summary>
    public bool RequireGuidUser { get; set; } = true;

    /// <summary>
    /// Accept <see cref="TestAuthHandler.ClaimHeader"/> and <see cref="TestAuthHandler.JsonClaimHeader"/>.
    /// Off by default, and a request carrying either then fails to authenticate: where the application
    /// derives permissions from the database, a claim a test writes itself would stand in for the rows
    /// that should grant it. Turn it on for an application that reads a claim only a token carries
    /// (<c>client_id</c>, the identity provider's roles).
    /// </summary>
    public bool ClaimHeaders { get; set; }
}

/// <summary>
/// Stands in for the identity provider, minting the identity a validated token would have produced.
/// </summary>
/// <remarks>
/// <para>
/// This replaces only token validation. Everything downstream is real: the application's claims
/// transformer runs on the identity this mints and derives every permission claim from the database,
/// so what an actor may do is decided by the rows a test seeds.
/// </para>
/// <para>
/// The <c>scope</c> claims come from <c>Authorization:AuthorizationScope</c>, the key the Crucible APIs
/// read, because their default policies require the configured scopes. A request may name its own
/// (<see cref="ScopeHeader"/>), as a machine-to-machine caller's token carries different scopes from a
/// user's.
/// </para>
/// <para>
/// A token carries a <c>sub</c> (<see cref="UserHeader"/>), optionally a <c>name</c> (<see cref="NameHeader"/>)
/// and an <c>email</c> (<see cref="EmailHeader"/>), and any other claim an identity provider issues and
/// the application reads (<see cref="ClaimHeader"/>, <see cref="JsonClaimHeader"/>): a <c>client_id</c>
/// for a service account, or the IdP roles claim, where the host turns them on
/// (<see cref="TestAuthHandlerOptions.ClaimHeaders"/>). A request with neither a user nor a claim header
/// carries no token, and gets a 401 from an authorized route.
/// </para>
/// </remarks>
public sealed class TestAuthHandler(
    IOptionsMonitor<TestAuthHandlerOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IConfiguration configuration) : AuthenticationHandler<TestAuthHandlerOptions>(options, logger, encoder)
{
    /// <summary>The scheme name <c>AddTestAuthentication</c> registers by default.</summary>
    public const string SchemeName = "Test";

    /// <summary>The user id, which becomes the <c>sub</c> claim.</summary>
    public const string UserHeader = "X-Test-User";

    /// <summary>
    /// The <c>name</c> claim. The claims services of the Crucible APIs write it to the user row when they
    /// create one.
    /// </summary>
    public const string NameHeader = "X-Test-Name";

    /// <summary>The <c>email</c> claim.</summary>
    public const string EmailHeader = "X-Test-Email";

    /// <summary>
    /// The request's <c>scope</c> claims, space-separated, in place of
    /// <c>Authorization:AuthorizationScope</c> for that request alone.
    /// </summary>
    public const string ScopeHeader = "X-Test-Scope";

    /// <summary>Any other token claim, as <c>type=value</c>; repeat the header for several claims.</summary>
    public const string ClaimHeader = "X-Test-Claim";

    /// <summary>
    /// A token claim whose value is JSON, as <c>type=json</c>, the way the JWT handler reads a nested
    /// claim such as Keycloak's <c>realm_access</c>.
    /// </summary>
    public const string JsonClaimHeader = "X-Test-Json-Claim";

    /// <summary>The value type the JWT handler gives a JSON claim (<c>JsonClaimValueTypes.Json</c>).</summary>
    private const string JsonValueType = "JSON";

    private const string BearerPrefix = "Bearer ";

    private readonly string[] _scopes = Scopes(configuration["Authorization:AuthorizationScope"]);

    /// <inheritdoc />
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        bool hasUser = Request.Headers.TryGetValue(UserHeader, out var user) || TryBearerUser(out user);
        bool hasClaims = Request.Headers.TryGetValue(ClaimHeader, out var extra);
        bool hasJson = Request.Headers.TryGetValue(JsonClaimHeader, out var json);

        if ((hasClaims || hasJson) && !Options.ClaimHeaders)
        {
            return Task.FromResult(AuthenticateResult.Fail(
                $"{ClaimHeader} and {JsonClaimHeader} are off for this host. Turn them on with " +
                "TestAuthenticationOptions.ClaimHeaders, or seed what the application derives claims from."));
        }

        if (!hasUser && !hasClaims && !hasJson)
        {
            // NoResult rather than Fail, so the pipeline challenges and the response is a 401. This is
            // what makes an unauthenticated request testable.
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        List<Claim> claims = [];

        if (hasUser)
        {
            if (Options.RequireGuidUser && !Guid.TryParse(user.ToString(), out _))
            {
                return Task.FromResult(AuthenticateResult.Fail($"{UserHeader} is not a Guid: '{user}'."));
            }

            claims.Add(new Claim("sub", user.ToString()));
        }

        if (Request.Headers.TryGetValue(NameHeader, out var name))
        {
            claims.Add(new Claim("name", name.ToString()));
        }

        if (Request.Headers.TryGetValue(EmailHeader, out var email))
        {
            claims.Add(new Claim("email", email.ToString()));
        }

        if (!string.IsNullOrEmpty(Options.Issuer))
        {
            claims.Add(new Claim("iss", Options.Issuer));
        }

        var scopes = Request.Headers.TryGetValue(ScopeHeader, out var requested) ? Scopes(requested.ToString()) : _scopes;
        claims.AddRange(scopes.Select(scope => new Claim("scope", scope)));

        if (!TryAddPairs(claims, extra, ClaimHeader, valueType: null, out var failure) ||
            !TryAddPairs(claims, json, JsonClaimHeader, JsonValueType, out failure))
        {
            return Task.FromResult(AuthenticateResult.Fail(failure));
        }

        // The name this handler was registered under: SchemeName, or the application's own scheme name
        // where the factory installed it in that scheme's place.
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));

        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }

    private static bool TryAddPairs(
        List<Claim> claims,
        StringValues pairs,
        string header,
        string? valueType,
        out string failure)
    {
        failure = string.Empty;

        foreach (string? pair in pairs)
        {
            if (string.IsNullOrEmpty(pair))
            {
                continue;
            }

            int split = pair.IndexOf('=', StringComparison.Ordinal);

            if (split <= 0)
            {
                failure = $"{header} is not type={(valueType is null ? "value" : "json")}: '{pair}'.";
                return false;
            }

            claims.Add(valueType is null
                ? new Claim(pair[..split], pair[(split + 1)..])
                : new Claim(pair[..split], pair[(split + 1)..], valueType));
        }

        return true;
    }

    /// <summary>
    /// The user from <c>Authorization: Bearer &lt;id&gt;</c>, when the host opted in and the value is a
    /// Guid. Anything else is no identity rather than a failure: the factory may send every client a fixed
    /// token for the application to forward.
    /// </summary>
    private bool TryBearerUser(out StringValues user)
    {
        user = default;

        if (!Options.UserFromBearer)
        {
            return false;
        }

        var authorization = Request.Headers.Authorization.ToString();

        if (!authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(authorization[BearerPrefix.Length..].Trim(), out _))
        {
            return false;
        }

        user = authorization[BearerPrefix.Length..].Trim();
        return true;
    }

    private static string[] Scopes(string? value) =>
        (value ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
