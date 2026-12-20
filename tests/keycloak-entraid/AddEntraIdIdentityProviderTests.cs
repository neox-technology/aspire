using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Neox.Aspire.Hosting.Azure;
using Neox.Aspire.Hosting.Keycloak;
using Neox.Aspire.Hosting.Keycloak.EntraId;
using Xunit;

namespace Neox.Aspire.Hosting.Keycloak.EntraId.Tests;

public sealed class AddEntraIdIdentityProviderTests
{
    [Fact]
    public void AddEntraIdIdentityProvider_throws_when_registration_has_a_secret()
    {
        var builder = DistributedApplication.CreateBuilder();
        var keycloak = CreateKeycloak(builder, "auth-with-secret");
        var realm = keycloak.AddRealm(realm: "neox");
        var secret = builder.AddParameter("entra-secret", "placeholder", secret: true);
        var app = builder.AddAzureAppRegistration("entra-app").WithSecret(secret);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            realm.AddEntraIdIdentityProvider(EntraIdInstance.Workforce, app));

        Assert.Contains("WithSecret", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddEntraIdIdentityProvider_rejects_a_secret_tenant_parameter()
    {
        var builder = DistributedApplication.CreateBuilder();
        var keycloak = CreateKeycloak(builder, "auth-secret-tenant");
        var realm = keycloak.AddRealm(realm: "neox");
        var app = builder.AddAzureAppRegistration("entra-app");
        var tenant = builder.AddParameter("entra-tenant", "tenant-guid", secret: true);

        Assert.Throws<ArgumentException>(() =>
            realm.AddEntraIdIdentityProvider(EntraIdInstance.Workforce, app, tenantId: tenant));
    }

    [Fact]
    public void AddEntraIdIdentityProvider_with_client_id_parameter_registers_federated_provider()
    {
        var builder = DistributedApplication.CreateBuilder();
        var keycloak = CreateKeycloak(builder, "auth-client-id");
        var realm = keycloak.AddRealm(realm: "neox");
        var clientId = builder.AddParameter("entra-client-id", "client-guid");
        var tenant = builder.AddParameter("entra-tenant-id", "org-tenant-guid");

        var idp = realm.AddEntraIdIdentityProvider(
            EntraIdInstance.Workforce,
            clientId,
            tenant,
            alias: "microsoft-org");

        Assert.Equal(KeycloakEntraIdProviderIds.FederatedAssertion, idp.Resource.ProviderId);

        var config = Assert.Single(builder.Resources.OfType<KeycloakEntraIdConfigResource>());
        var annotation = Assert.Single(config.Annotations.OfType<KeycloakEntraIdIdentityProviderAnnotation>());

        Assert.Same(clientId.Resource, annotation.ClientIdParameter);
        Assert.Same(tenant.Resource, annotation.TenantIdParameter);
        Assert.Null(annotation.AppRegistration);
        Assert.Contains(
            keycloak.Resource.Annotations.OfType<WaitAnnotation>(),
            w => ReferenceEquals(w.Resource, config));
    }

    [Fact]
    public void AddEntraIdIdentityProvider_rejects_a_secret_client_id_parameter()
    {
        var builder = DistributedApplication.CreateBuilder();
        var keycloak = CreateKeycloak(builder, "auth-secret-client-id");
        var realm = keycloak.AddRealm(realm: "neox");
        var clientId = builder.AddParameter("entra-client-id", "client-guid", secret: true);

        Assert.Throws<ArgumentException>(() =>
            realm.AddEntraIdIdentityProvider(EntraIdInstance.Workforce, clientId));
    }

    [Fact]
    public void BuildIdentityProviderConfig_has_no_secret_and_uses_the_tenant_endpoints()
    {
        var discovery = KeycloakEntraIdHostingExtensions.BuildDiscoveryEndpoint(
            "https://login.microsoftonline.com/",
            " org-tenant-guid ");
        var metadata = new KeycloakEntraIdHostingExtensions.OidcDiscoveryMetadata(
            AuthorizationUrl: "https://login.microsoftonline.com/org-tenant-guid/oauth2/v2.0/authorize",
            TokenUrl: "https://login.microsoftonline.com/org-tenant-guid/oauth2/v2.0/token",
            JwksUrl: "https://login.microsoftonline.com/org-tenant-guid/discovery/v2.0/keys",
            Issuer: "https://login.microsoftonline.com/org-tenant-guid/v2.0",
            UserInfoUrl: "https://graph.microsoft.com/oidc/userinfo",
            LogoutUrl: null);

        var config = KeycloakEntraIdHostingExtensions.BuildIdentityProviderConfig("client-guid", discovery, metadata);

        Assert.Equal(
            "https://login.microsoftonline.com/org-tenant-guid/v2.0/.well-known/openid-configuration",
            discovery);
        Assert.Equal("client-guid", config["clientId"]);
        Assert.Equal(metadata.Issuer, config["issuer"]);
        Assert.Equal(metadata.TokenUrl, config["tokenUrl"]);
        Assert.Equal(metadata.JwksUrl, config["jwksUrl"]);
        Assert.Equal("true", config["validateSignature"]);
        Assert.Equal("true", config["useJwksUrl"]);
        Assert.Equal("true", config["pkceEnabled"]);
        Assert.Equal("S256", config["pkceMethod"]);
        Assert.Equal("openid profile email", config["defaultScope"]);
        Assert.False(config.ContainsKey("clientSecret"));
        Assert.False(config.ContainsKey("clientAuthMethod"));
        Assert.False(config.ContainsKey("logoutUrl"));
    }

    // aspire#34 CA1: a generic tenant (from tenantId or Azure:TenantId, both go through BuildDiscoveryEndpoint)
    // is refused before any config is written (decision D-3, IAM-RG-03.2.2).
    [Theory]
    [InlineData("common")]
    [InlineData("Organizations")]
    [InlineData(" consumers ")]
    public void CA1_BuildDiscoveryEndpoint_refuses_a_generic_tenant(string tenantId)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            KeycloakEntraIdHostingExtensions.BuildDiscoveryEndpoint("https://login.microsoftonline.com", tenantId));

        Assert.Contains("one organization", ex.Message, StringComparison.Ordinal);
    }

    // aspire#34 CA2: a tenant-independent issuer is refused.
    [Fact]
    public void CA2_BuildIdentityProviderConfig_refuses_a_tenant_independent_issuer()
    {
        var metadata = new KeycloakEntraIdHostingExtensions.OidcDiscoveryMetadata(
            AuthorizationUrl: "https://login.microsoftonline.com/common/oauth2/v2.0/authorize",
            TokenUrl: "https://login.microsoftonline.com/common/oauth2/v2.0/token",
            JwksUrl: "https://login.microsoftonline.com/common/discovery/v2.0/keys",
            Issuer: "https://login.microsoftonline.com/{tenantid}/v2.0",
            UserInfoUrl: null,
            LogoutUrl: null);

        Assert.Throws<InvalidOperationException>(() =>
            KeycloakEntraIdHostingExtensions.BuildIdentityProviderConfig(
                "client-guid",
                "https://login.microsoftonline.com/x/v2.0/.well-known/openid-configuration",
                metadata));
    }

    // aspire#34 CA3: an organization tenant (id or domain) keeps the current behavior.
    [Theory]
    [InlineData("11111111-2222-3333-4444-555555555555")]
    [InlineData("contoso.onmicrosoft.com")]
    [InlineData("common-corp.com")]
    public void CA3_BuildDiscoveryEndpoint_keeps_an_organization_tenant(string tenantId)
    {
        var discovery = KeycloakEntraIdHostingExtensions.BuildDiscoveryEndpoint(
            "https://login.microsoftonline.com/",
            tenantId);

        Assert.Equal(
            $"https://login.microsoftonline.com/{tenantId}/v2.0/.well-known/openid-configuration",
            discovery);
    }

    [Fact]
    public void AddEntraIdIdentityProvider_registers_federated_stub_and_config_gate_without_secret()
    {
        var builder = DistributedApplication.CreateBuilder();

        builder.Configuration["Azure:TenantId"] = "tenant-guid";

        var keycloak = CreateKeycloak(builder, "auth-entra-idp");
        var realm = keycloak.AddRealm(realm: "neox");
        var app = builder.AddAzureAppRegistration("entra-app");

        var idp = realm.AddEntraIdIdentityProvider(
            EntraIdInstance.Workforce,
            app,
            alias: "microsoft",
            displayName: "Microsoft Entra ID");

        Assert.Equal("microsoft", idp.Resource.Alias);
        Assert.Equal("oidc-federated-assertion", idp.Resource.ProviderId);
        Assert.Same(realm.Resource, idp.Resource.Parent);
        Assert.IsAssignableFrom<IResourceWithParent<KeycloakRealmResource>>(idp.Resource);

        var config = Assert.Single(builder.Resources.OfType<KeycloakEntraIdConfigResource>());

        Assert.Equal($"{idp.Resource.Name}-config", config.Name);
        Assert.Same(idp.Resource, config.IdentityProvider);
        Assert.Contains(
            config.Annotations.OfType<WaitAnnotation>(),
            w => ReferenceEquals(w.Resource, app.Resource));
        Assert.DoesNotContain(
            config.Annotations.OfType<WaitAnnotation>(),
            w => w.Resource is EntraIdPasswordCredentialResource);
        Assert.DoesNotContain(
            builder.Resources.OfType<EntraIdPasswordCredentialResource>(),
            _ => true);
        Assert.Contains(
            keycloak.Resource.Annotations.OfType<WaitAnnotation>(),
            w => ReferenceEquals(w.Resource, config));
        Assert.DoesNotContain(
            keycloak.Resource.Annotations.OfType<WaitAnnotation>(),
            w => ReferenceEquals(w.Resource, idp.Resource));

        using var document = ReadRealmJson(builder, "auth-entra-idp", "neox");
        var providers = document.RootElement.GetProperty("identityProviders");

        Assert.Equal(1, providers.GetArrayLength());
        Assert.Equal("microsoft", providers[0].GetProperty("alias").GetString());
        Assert.Equal("oidc-federated-assertion", providers[0].GetProperty("providerId").GetString());
        Assert.False(
            providers[0].TryGetProperty("config", out var providerConfig)
            && providerConfig.TryGetProperty("clientSecret", out _));
        Assert.Equal("Microsoft Entra ID", providers[0].GetProperty("displayName").GetString());

        var mappers = document.RootElement.GetProperty("identityProviderMappers");

        Assert.Equal(2, mappers.GetArrayLength());

        var emailMapper = Assert.Single(
            mappers.EnumerateArray(),
            mapper => mapper.GetProperty("name").GetString() == "email");

        Assert.Equal("microsoft", emailMapper.GetProperty("identityProviderAlias").GetString());
        Assert.Equal(
            "oidc-user-attribute-idp-mapper",
            emailMapper.GetProperty("identityProviderMapper").GetString());
        Assert.Equal("email", emailMapper.GetProperty("config").GetProperty("claim").GetString());
        Assert.Equal("email", emailMapper.GetProperty("config").GetProperty("user.attribute").GetString());
        Assert.Equal("INHERIT", emailMapper.GetProperty("config").GetProperty("syncMode").GetString());

        var preferredUsernameMapper = Assert.Single(
            mappers.EnumerateArray(),
            mapper => mapper.GetProperty("name").GetString() == "preferred_username-email");

        Assert.Equal("microsoft", preferredUsernameMapper.GetProperty("identityProviderAlias").GetString());
        Assert.Equal(
            "preferred_username",
            preferredUsernameMapper.GetProperty("config").GetProperty("claim").GetString());
        Assert.Equal(
            "email",
            preferredUsernameMapper.GetProperty("config").GetProperty("user.attribute").GetString());
    }

    [Fact]
    public void AddEntraIdIdentityProvider_registers_broker_web_redirect_when_uri_provided()
    {
        var builder = DistributedApplication.CreateBuilder();
        var keycloak = CreateKeycloak(builder, "auth-broker");
        var realm = keycloak.AddRealm(realm: "neox");
        var app = builder.AddAzureAppRegistration("entra-app");
        var brokerUri = new Uri("https://localhost/realms/neox/broker/microsoft/endpoint");

        realm.AddEntraIdIdentityProvider(
            EntraIdInstance.Workforce,
            app,
            brokerRedirectUri: brokerUri);

        Assert.Contains(
            builder.Resources.OfType<AzureEntraIdWebApplicationResource>(),
            web => web.Name == "microsoft-broker");
    }

    private static IResourceBuilder<KeycloakResource> CreateKeycloak(
        IDistributedApplicationBuilder builder,
        string name)
    {
        var password = builder.AddParameter($"{name}-password", "admin", secret: true);

        return builder.AddKeycloak(name, adminPassword: password);
    }

    private static JsonDocument ReadRealmJson(
        IDistributedApplicationBuilder builder,
        string keycloakName,
        string realm)
    {
        var importDirectory = Path.GetFullPath(
            Path.Combine(".aspire", "keycloak-realms", keycloakName),
            builder.AppHostDirectory);
        var json = File.ReadAllText(Path.Combine(importDirectory, $"{realm}-realm.json"));

        return JsonDocument.Parse(json);
    }
}
