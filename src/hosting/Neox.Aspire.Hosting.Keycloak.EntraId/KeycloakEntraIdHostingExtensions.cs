using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Neox.Aspire.Hosting.Azure;
using Neox.Keycloak.Provisioning.Realm;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Neox.Aspire.Hosting.Keycloak.EntraId;

/// <summary>
/// Extensions that wire an Entra ID app registration as a Keycloak OIDC identity provider.
/// </summary>
public static class KeycloakEntraIdHostingExtensions {

    /// <summary>
    /// Registers an Entra ID app registration as a Keycloak identity provider on the realm, without any secret.
    /// The provider type is <see cref="KeycloakEntraIdProviderIds.FederatedAssertion"/>: Keycloak authenticates
    /// to Entra ID with its federated workload token, never with a client secret or a certificate.
    /// The registration must not call <c>WithSecret</c>. The OIDC config is written into realm JSON at
    /// initialize time (<c>aspire run</c>) by a non-parented config gate that Keycloak <c>WaitFor</c>s.
    /// </summary>
    /// <param name="tenantId">
    /// Optional non-secret tenant that restricts the provider (for example the tenant of one organization on a
    /// multi-tenant registration). Defaults to the AppHost configuration <c>Azure:TenantId</c>.
    /// </param>
    public static IResourceBuilder<KeycloakIdentityProviderResource> AddEntraIdIdentityProvider(
        this IResourceBuilder<KeycloakRealmResource> realm,
        EntraIdInstance instance,
        IResourceBuilder<AzureEntraIdAppRegistrationResource> appRegistration,
        string alias = "microsoft",
        string? displayName = null,
        Uri? brokerRedirectUri = null,
        IResourceBuilder<ParameterResource>? tenantId = null) {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(appRegistration);
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);

        var registration = appRegistration.Resource;

        if (registration.PasswordCredentials.Count > 0) {
            throw new InvalidOperationException(
                $"App registration '{registration.Name}' must not call WithSecret: the Entra ID identity provider "
                + "authenticates with a federated assertion, without any client secret.");
        }

        EnsureNotSecret(tenantId, nameof(tenantId));

        if (brokerRedirectUri is not null) {
            appRegistration
                .AddWebApplication($"{alias}-broker")
                .WithRedirectUri(brokerRedirectUri);
        }

        var annotation = new KeycloakEntraIdIdentityProviderAnnotation {
            Instance = instance,
            AppRegistration = registration,
            TenantIdParameter = tenantId?.Resource,
        };

        return AddFederatedIdentityProvider(realm, annotation, alias, displayName, waitFor: appRegistration);
    }

    /// <summary>
    /// Registers as a Keycloak identity provider an Entra ID app registration managed outside the AppHost
    /// (for example by infrastructure code), from its non-secret client id. Same provider type and rules as the
    /// app registration overload: no secret, federated assertion only.
    /// </summary>
    /// <param name="clientId">Non-secret parameter holding the client id of the registration.</param>
    /// <param name="tenantId">
    /// Optional non-secret tenant that restricts the provider. Defaults to the AppHost configuration
    /// <c>Azure:TenantId</c>.
    /// </param>
    public static IResourceBuilder<KeycloakIdentityProviderResource> AddEntraIdIdentityProvider(
        this IResourceBuilder<KeycloakRealmResource> realm,
        EntraIdInstance instance,
        IResourceBuilder<ParameterResource> clientId,
        IResourceBuilder<ParameterResource>? tenantId = null,
        string alias = "microsoft",
        string? displayName = null) {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);

        EnsureNotSecret(clientId, nameof(clientId));
        EnsureNotSecret(tenantId, nameof(tenantId));

        var annotation = new KeycloakEntraIdIdentityProviderAnnotation {
            Instance = instance,
            ClientIdParameter = clientId.Resource,
            TenantIdParameter = tenantId?.Resource,
        };

        return AddFederatedIdentityProvider(realm, annotation, alias, displayName, waitFor: null);
    }

    private static void EnsureNotSecret(IResourceBuilder<ParameterResource>? parameter, string argumentName) {
        if (parameter is not null && parameter.Resource.Secret) {
            throw new ArgumentException(
                $"Parameter '{parameter.Resource.Name}' must not be secret: the Entra ID identity provider only "
                + "takes non-secret values.",
                argumentName);
        }
    }

    private static IResourceBuilder<KeycloakIdentityProviderResource> AddFederatedIdentityProvider(
        IResourceBuilder<KeycloakRealmResource> realm,
        KeycloakEntraIdIdentityProviderAnnotation annotation,
        string alias,
        string? displayName,
        IResourceBuilder<AzureEntraIdAppRegistrationResource>? waitFor) {
        var idp = realm.AddIdentityProvider(alias, KeycloakEntraIdProviderIds.FederatedAssertion, representation => {
            representation.DisplayName = displayName ?? "Microsoft";
            representation.Enabled = true;
        });

        KeycloakHostingExtensions.MutateRealmJson(
            realm.Resource,
            representation => EnsureEmailClaimMappers(representation, alias));

        var config = new KeycloakEntraIdConfigResource($"{idp.Resource.Name}-config", idp.Resource);
        var configBuilder = realm.ApplicationBuilder.AddResource(config)
            .ExcludeFromManifest()
            .WithAnnotation(annotation)
            .WithInitialState(new CustomResourceSnapshot {
                ResourceType = "KeycloakEntraIdConfig",
                State = KnownResourceStates.NotStarted,
                Properties = [],
            });

        if (waitFor is not null) {
            configBuilder = configBuilder.WaitFor(waitFor);
        }

        configBuilder = configBuilder.OnInitializeResource(async (resource, evt, ct) => {
            try {
                await EnsureEntraIdConfigAsync(resource, evt.Services, evt.Logger, ct).ConfigureAwait(false);
                await evt.Notifications.PublishUpdateAsync(resource, snapshot => snapshot with {
                    State = new ResourceStateSnapshot(KnownResourceStates.Running, KnownResourceStateStyles.Success),
                }).ConfigureAwait(false);
            }
            catch (Exception ex) {
                evt.Logger.LogError(
                    ex,
                    "Failed to configure Keycloak Entra ID identity provider '{Alias}'.",
                    resource.IdentityProvider.Alias);
                await evt.Notifications.PublishUpdateAsync(resource, snapshot => snapshot with {
                    State = new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error),
                }).ConfigureAwait(false);
            }
        });

        var keycloakBuilder = realm.ApplicationBuilder.CreateResourceBuilder(realm.Resource.Parent);

        keycloakBuilder.WaitFor(configBuilder);

        return idp;
    }

    /// <summary>
    /// Builds the identity provider config written into realm JSON: client id, tenant endpoints, signature
    /// validation and PKCE. Never a client secret nor a client authentication method.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> BuildIdentityProviderConfig(
        string clientId,
        string discoveryEndpoint,
        OidcDiscoveryMetadata metadata) {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(discoveryEndpoint);
        ArgumentNullException.ThrowIfNull(metadata);

        if (metadata.Issuer.Contains("{tenantid}", StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidOperationException(
                $"OIDC discovery document at '{discoveryEndpoint}' has the tenant-independent issuer "
                + $"'{metadata.Issuer}': the Entra ID identity provider must use the issuer of one organization's "
                + "tenant.");
        }

        var config = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["clientId"] = clientId,
            ["defaultScope"] = "openid profile email",
            ["useDiscoveryEndpoint"] = "true",
            ["discoveryEndpoint"] = discoveryEndpoint,
            ["authorizationUrl"] = metadata.AuthorizationUrl,
            ["tokenUrl"] = metadata.TokenUrl,
            ["jwksUrl"] = metadata.JwksUrl,
            ["issuer"] = metadata.Issuer,
            ["useJwksUrl"] = "true",
            ["validateSignature"] = "true",
            ["pkceEnabled"] = "true",
            ["pkceMethod"] = "S256",
        };

        if (!string.IsNullOrEmpty(metadata.UserInfoUrl)) {
            config["userInfoUrl"] = metadata.UserInfoUrl;
        }

        if (!string.IsNullOrEmpty(metadata.LogoutUrl)) {
            config["logoutUrl"] = metadata.LogoutUrl;
        }

        return config;
    }

    internal static string BuildDiscoveryEndpoint(string instanceUrl, string tenantId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceUrl);

        var tenant = EnsureOrganizationTenant(tenantId);

        return $"{instanceUrl.TrimEnd('/')}/{tenant}/v2.0/.well-known/openid-configuration";
    }

    /// <summary>
    /// Returns the trimmed tenant, or throws when it is a generic Entra tenant (<c>common</c>,
    /// <c>organizations</c>, <c>consumers</c>): one Keycloak provider per organization, restricted to the tenant
    /// of that organization, so that only accounts of that tenant sign in.
    /// </summary>
    internal static string EnsureOrganizationTenant(string tenantId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        var tenant = tenantId.Trim();

        if (GenericTenants.Contains(tenant)) {
            throw new InvalidOperationException(
                $"Tenant '{tenant}' is a generic Entra tenant: the Entra ID identity provider must be restricted to "
                + "the tenant of one organization (its id or domain), never 'common', 'organizations' nor "
                + "'consumers'. Declare one provider per organization, each with its own tenantId.");
        }

        return tenant;
    }

    private static readonly HashSet<string> GenericTenants =
        new(["common", "organizations", "consumers"], StringComparer.OrdinalIgnoreCase);

    private static void EnsureEmailClaimMappers(RealmRepresentation representation, string identityProviderAlias) {
        ArgumentNullException.ThrowIfNull(representation);
        ArgumentException.ThrowIfNullOrWhiteSpace(identityProviderAlias);

        representation.IdentityProviderMappers ??= [];

        UpsertUserAttributeMapper(
            representation.IdentityProviderMappers,
            identityProviderAlias,
            name: "email",
            claim: "email");
        UpsertUserAttributeMapper(
            representation.IdentityProviderMappers,
            identityProviderAlias,
            name: "preferred_username-email",
            claim: "preferred_username");
    }

    private static async Task EnsureEntraIdConfigAsync(
            KeycloakEntraIdConfigResource config,
        IServiceProvider services,
        ILogger logger,
        CancellationToken cancellationToken) {
        var executionContext = services.GetService<DistributedApplicationExecutionContext>();

        if (executionContext is null || !executionContext.IsRunMode) {
            return;
        }

        var identityProvider = config.IdentityProvider;
        var annotation = config.Annotations.OfType<KeycloakEntraIdIdentityProviderAnnotation>().SingleOrDefault()
            ?? throw new InvalidOperationException(
                $"Config resource '{config.Name}' is missing KeycloakEntraIdIdentityProviderAnnotation.");

        var clientId = annotation.AppRegistration is { } appRegistration
            ? await appRegistration.ClientId.GetValueAsync(cancellationToken).ConfigureAwait(false)
            : await annotation.ClientIdParameter!.GetValueAsync(cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrEmpty(clientId)) {
            throw new InvalidOperationException(
                $"Client id of the Entra ID identity provider '{identityProvider.Alias}' is empty.");
        }

        var tenantId = annotation.TenantIdParameter is { } tenantParameter
            ? await tenantParameter.GetValueAsync(cancellationToken).ConfigureAwait(false)
            : services.GetService<IConfiguration>()?["Azure:TenantId"];

        if (string.IsNullOrWhiteSpace(tenantId)) {
            throw new InvalidOperationException(
                "A tenant is required to build the Entra OIDC discovery endpoint: pass tenantId or set the AppHost "
                + "configuration 'Azure:TenantId'.");
        }

        var instanceUrl = await annotation.Instance.ResolveBaseUrlAsync(cancellationToken).ConfigureAwait(false);
        var discoveryEndpoint = BuildDiscoveryEndpoint(instanceUrl, tenantId);

        // Keycloak does not resolve discovery at login time when only discoveryEndpoint is set
        // (Admin UI calls importFromUrl and persists authorizationUrl/tokenUrl/…). Fetch metadata here.
        var metadata = await FetchOidcDiscoveryAsync(discoveryEndpoint, cancellationToken).ConfigureAwait(false);
        var providerConfig = BuildIdentityProviderConfig(clientId, discoveryEndpoint, metadata);

        logger.LogInformation(
            "Writing Entra OIDC identity provider '{Alias}' into Keycloak realm '{Realm}' (discovery {Discovery}).",
            identityProvider.Alias,
            identityProvider.Parent.Realm,
            discoveryEndpoint);

        KeycloakHostingExtensions.MutateRealmJson(identityProvider.Parent, representation => {
            representation.IdentityProviders ??= [];

            var idp = representation.IdentityProviders.GetOrAdd(
                i => string.Equals(i.Alias, identityProvider.Alias, StringComparison.Ordinal),
                new IdentityProviderRepresentation {
                    Alias = identityProvider.Alias,
                    ProviderId = identityProvider.ProviderId,
                    Enabled = true,
                });

            idp.Alias = identityProvider.Alias;
            idp.ProviderId = identityProvider.ProviderId;
            idp.Enabled = true;
            idp.Config ??= new ConcurrentDictionary<string, string>();
            idp.Config.TryRemove("clientSecret", out _);
            idp.Config.TryRemove("clientAuthMethod", out _);

            foreach (var (key, value) in providerConfig) {
                idp.Config[key] = value;
            }

            EnsureEmailClaimMappers(representation, identityProvider.Alias);
        });
    }

    private static async Task<OidcDiscoveryMetadata> FetchOidcDiscoveryAsync(
        string discoveryEndpoint,
        CancellationToken cancellationToken) {
        using var http = new HttpClient();
        using var response = await http.GetAsync(discoveryEndpoint, cancellationToken).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var root = document.RootElement;

        static string Require(JsonElement root, string name, string discoveryEndpoint) {
            if (root.TryGetProperty(name, out var property) && property.GetString() is { Length: > 0 } value) {
                return value;
            }

            throw new InvalidOperationException(
                $"OIDC discovery document at '{discoveryEndpoint}' is missing required property '{name}'.");
        }

        return new OidcDiscoveryMetadata(
            AuthorizationUrl: Require(root, "authorization_endpoint", discoveryEndpoint),
            TokenUrl: Require(root, "token_endpoint", discoveryEndpoint),
            JwksUrl: Require(root, "jwks_uri", discoveryEndpoint),
            Issuer: Require(root, "issuer", discoveryEndpoint),
            UserInfoUrl: root.TryGetProperty("userinfo_endpoint", out var userInfo)
                ? userInfo.GetString()
                : null,
            LogoutUrl: root.TryGetProperty("end_session_endpoint", out var endSession)
                ? endSession.GetString()
                : null);
    }

    private static void UpsertUserAttributeMapper(
            ConcurrentBag<IdentityProviderMapperRepresentation> mappers,
        string identityProviderAlias,
        string name,
        string claim) {
        var mapper = mappers.GetOrAdd(
            existing =>
                string.Equals(existing.Name, name, StringComparison.Ordinal)
                && string.Equals(existing.IdentityProviderAlias, identityProviderAlias, StringComparison.Ordinal),
            new IdentityProviderMapperRepresentation {
                Name = name,
                IdentityProviderAlias = identityProviderAlias,
                IdentityProviderMapper = "oidc-user-attribute-idp-mapper",
            });

        mapper.IdentityProviderAlias = identityProviderAlias;
        mapper.IdentityProviderMapper = "oidc-user-attribute-idp-mapper";
        mapper.Config = new ConcurrentDictionary<string, string>(StringComparer.Ordinal) {
            ["syncMode"] = "INHERIT",
            ["claim"] = claim,
            ["user.attribute"] = "email",
        };
    }

    internal sealed record OidcDiscoveryMetadata(
        string AuthorizationUrl,
        string TokenUrl,
        string JwksUrl,
        string Issuer,
        string? UserInfoUrl,
        string? LogoutUrl);
}