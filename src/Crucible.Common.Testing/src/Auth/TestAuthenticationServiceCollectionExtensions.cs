// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace Crucible.Common.Testing;

/// <summary>Options for <see cref="TestAuthenticationServiceCollectionExtensions.AddTestAuthentication"/>.</summary>
public sealed class TestAuthenticationOptions
{
    /// <summary>
    /// The schemes <see cref="TestAuthHandler"/> handles. A name the application already registers
    /// (<c>Bearer</c>, where a hub or controller names it in <c>[Authorize(AuthenticationSchemes = ...)]</c>)
    /// keeps its registration and gets this handler in place of its own; the application's other schemes
    /// (API keys, cookies) stay real. A new name is added. Defaults to <see cref="TestAuthHandler.SchemeName"/>.
    /// </summary>
    public IList<string> Schemes { get; } = [TestAuthHandler.SchemeName];

    /// <summary>
    /// Make the first of <see cref="Schemes"/> the default for authenticating, challenging and forbidding.
    /// On by default; turn it off where the application's own defaults already name that scheme.
    /// </summary>
    public bool SetDefaultScheme { get; set; } = true;

    /// <summary>The <c>iss</c> claim every identity carries. Null means none.</summary>
    public string? Issuer { get; set; }

    /// <summary>Read the user from <c>Authorization: Bearer &lt;user id&gt;</c>; see <see cref="TestAuthHandlerOptions.UserFromBearer"/>.</summary>
    public bool UserFromBearer { get; set; }

    /// <summary>Fail a user header that is not a Guid; see <see cref="TestAuthHandlerOptions.RequireGuidUser"/>.</summary>
    public bool RequireGuidUser { get; set; } = true;

    /// <summary>Accept the claim headers; see <see cref="TestAuthHandlerOptions.ClaimHeaders"/>. Off by default.</summary>
    public bool ClaimHeaders { get; set; }
}

/// <summary>Replaces token validation with <see cref="TestAuthHandler"/>.</summary>
public static class TestAuthenticationServiceCollectionExtensions
{
    /// <summary>
    /// Installs <see cref="TestAuthHandler"/> as the handler of <see cref="TestAuthenticationOptions.Schemes"/>.
    /// Call it from <c>ConfigureTestServices</c>.
    /// </summary>
    /// <remarks>
    /// Applied after every other configuration of <see cref="AuthenticationOptions"/>, so the application's
    /// <c>AddJwtBearer</c> has registered its scheme by then. Replacing the handler of an existing scheme
    /// rather than adding a second one under its name is what avoids the "scheme already exists" error,
    /// without removing the application's other schemes.
    /// </remarks>
    public static IServiceCollection AddTestAuthentication(
        this IServiceCollection services,
        Action<TestAuthenticationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new TestAuthenticationOptions();
        configure?.Invoke(options);

        if (options.Schemes.Count == 0)
        {
            throw new ArgumentException("Name at least one scheme for the test handler.", nameof(configure));
        }

        services.AddAuthentication();

        services.ConfigureAll<TestAuthHandlerOptions>(handler =>
        {
            handler.Issuer = options.Issuer;
            handler.UserFromBearer = options.UserFromBearer;
            handler.RequireGuidUser = options.RequireGuidUser;
            handler.ClaimHeaders = options.ClaimHeaders;
        });

        services.PostConfigure<AuthenticationOptions>(authentication =>
        {
            foreach (var name in options.Schemes)
            {
                if (authentication.SchemeMap.TryGetValue(name, out var scheme))
                {
                    scheme.HandlerType = typeof(TestAuthHandler);
                }
                else
                {
                    authentication.AddScheme<TestAuthHandler>(name, displayName: null);
                }
            }

            if (options.SetDefaultScheme)
            {
                var first = options.Schemes[0];
                authentication.DefaultScheme = first;
                authentication.DefaultAuthenticateScheme = first;
                authentication.DefaultChallengeScheme = first;
                authentication.DefaultForbidScheme = first;
            }
        });

        return services;
    }
}
