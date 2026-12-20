# Neox.Aspire.Hosting.Keycloak.EntraId

Bridge package that registers a Microsoft Entra ID **app registration** as a Keycloak
identity provider on a Neox Keycloak realm, **without any secret**.

Keycloak authenticates to Entra ID with a **federated assertion**: the provider type is
`oidc-federated-assertion` (`KeycloakEntraIdProviderIds.FederatedAssertion`). At token time it
sends, as `client_assertion`, the workload token found in the file named by
`AZURE_FEDERATED_TOKEN_FILE` (for example a SPIFFE JWT-SVID with audience
`api://AzureADTokenExchange`). Entra ID accepts it through a federated credential on the app
registration. There is no client secret, no certificate and no Graph `addPassword`.

## Quick Start

```csharp
using Neox.Aspire.Hosting.Azure;
using Neox.Aspire.Hosting.Keycloak;
using Neox.Aspire.Hosting.Keycloak.EntraId;

var entraApp = builder.AddAzureAppRegistration("auth-entra")
    .WithSupportedAccountType(SupportedAccountType.AzureADMultipleOrgs);   // no WithSecret

var keycloak = builder.AddKeycloak("auth", adminPassword: password);
var realm = keycloak.AddRealm(realm: "main");

realm.AddEntraIdIdentityProvider(
    EntraIdInstance.Workforce,
    entraApp,
    alias: "microsoft",
    displayName: "Microsoft",
    brokerRedirectUri: new Uri("https://auth.example.com/realms/main/broker/microsoft/endpoint"));
```

Registration managed outside the AppHost (infrastructure code), restricted to one tenant:

```csharp
var clientId = builder.AddParameter("auth-entra-client-id");   // not secret
var tenantId = builder.AddParameter("auth-entra-tenant-id");   // not secret

realm.AddEntraIdIdentityProvider(EntraIdInstance.Workforce, clientId, tenantId, alias: "microsoft");
```

## `AddEntraIdIdentityProvider`

- Throws `InvalidOperationException` when the app registration has a `WithSecret`, and
  `ArgumentException` when the client id or tenant parameter is secret.
- Calls Keycloak `AddIdentityProvider` with `providerId` `oidc-federated-assertion`
  (realm child / `IResourceWithParent`). The Keycloak image must ship this provider, and the
  Keycloak container must receive its federated token (`AZURE_FEDERATED_TOKEN_FILE`).
- `tenantId` (optional, non secret) restricts the provider to one tenant: discovery, issuer and
  endpoints of that tenant only. Default: AppHost configuration `Azure:TenantId`. A generic tenant
  (`common`, `organizations`, `consumers`) or a tenant-independent issuer (`{tenantid}`) is refused with
  `InvalidOperationException`: on a multi-tenant registration, declare one provider per organization, each
  with the tenant of that organization (for example alias `microsoft-<organization>`).
- Creates a non-parented config gate (`{idpName}-config`) that `WaitFor`s the registration (when the
  AppHost provisions it), then at initialize (`aspire run`) fetches the tenant OIDC discovery document
  and writes `clientId`, discovery URL, `authorizationUrl`, `tokenUrl`, `jwksUrl`, `issuer`, optional
  `userInfoUrl` / `logoutUrl`, `useJwksUrl` / `validateSignature` `true`, PKCE `S256` and
  `defaultScope` `openid profile email` into realm JSON. **Never** `clientSecret` nor
  `clientAuthMethod`.
- Writes realm `identityProviderMappers` for the IdP alias so `email` and `preferred_username`
  claims map to the user `email` attribute (`oidc-user-attribute-idp-mapper`, `syncMode=INHERIT`).
- Makes the Keycloak container `WaitFor` the config gate (not the IdP child — Aspire forbids
  waiting on a parented descendant) so realm import sees the final file.
- When `brokerRedirectUri` is set, registers an Entra web application `{alias}-broker` with that URI.

In publish mode the realm JSON carries the provider stub (alias, type, mappers); the published
config (client id, tenant endpoints) is set by the Kubernetes realm publication.

Out of scope: a provider open to every tenant (`common` / `organizations`): refused by design.
