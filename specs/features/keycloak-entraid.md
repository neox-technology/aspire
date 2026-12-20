# Keycloak Entra ID hosting

| Field | Value |
|-------|-------|
| Slug | `keycloak-entraid` |
| Status | implemented |
| Last code review | 2026-12-20 |

## Summary

Shipping bridge package **`Neox.Aspire.Hosting.Keycloak.EntraId`** under `src/hosting/Neox.Aspire.Hosting.Keycloak.EntraId/`. Namespace is `Neox.Aspire.Hosting.Keycloak.EntraId`. It references [`keycloak-hosting`](keycloak-hosting.md) and [`azure-entra-id`](azure-entra-id.md) and exposes **`AddEntraIdIdentityProvider`** on a **Keycloak realm resource**: registers a **Keycloak identity provider** child of type `oidc-federated-assertion` from an **Azure app registration resource** (or a non-secret client id parameter), **without any secret**: Keycloak authenticates to Entra ID with a federated assertion (workload token from `AZURE_FEDERATED_TOKEN_FILE`). Discovery URL comes from **Entra ID instance** + an optional non-secret tenant parameter (default AppHost `Azure:TenantId`). Client id and tenant endpoints are written into realm JSON at initialize time by a non-parented **config gate** resource (after `WaitFor` registration); the Keycloak container `WaitFor`s that gate (not the IdP child) so `WithRealmImport` sees the final file. Optional `brokerRedirectUri` registers an **Azure Entra ID web application** redirect for the Keycloak broker callback.

## User scenarios

1. **AppHost author wires Entra as a Keycloak IdP** — after `AddRealm` and `AddAzureAppRegistration(...)` (no `WithSecret`), calls `realm.AddEntraIdIdentityProvider(EntraIdInstance.Workforce, appRegistration, alias: "microsoft")` and gets a **Keycloak identity provider** child that fills OIDC config when Entra outputs are ready.
2. **AppHost author sets broker redirect on Entra** — passes `brokerRedirectUri` so the bridge `AddWebApplication`s `{alias}-broker` with that AbsoluteUri.
3. **AppHost author restricts the IdP to one tenant** — passes a non-secret `tenantId` parameter (for example the tenant of one organization on a multi-tenant registration), or uses the overload with a non-secret `clientId` parameter when the registration is managed outside the AppHost.
4. **Contributor runs unit tests** — in-process `CreateBuilder` under `tests/keycloak-entraid/` asserts Wait annotations, throw with a secret, the federated IdP stub in realm JSON and a config without secret; no live Azure or Graph.

## Business rules

1. **One Shipping bridge package** — `Neox.Aspire.Hosting.Keycloak.EntraId` is packable (`net10.0`); it does not own generic IdP builders (those live in [`keycloak-hosting`](keycloak-hosting.md)) or Entra Graph provisioning (those live in [`azure-entra-id`](azure-entra-id.md)).
2. **API** — `AddEntraIdIdentityProvider(EntraIdInstance instance, IResourceBuilder<AzureEntraIdAppRegistrationResource> appRegistration, string alias = "microsoft", string? displayName = null, Uri? brokerRedirectUri = null, IResourceBuilder<ParameterResource>? tenantId = null)` and `AddEntraIdIdentityProvider(EntraIdInstance instance, IResourceBuilder<ParameterResource> clientId, IResourceBuilder<ParameterResource>? tenantId = null, string alias = "microsoft", string? displayName = null)` return `IResourceBuilder<KeycloakIdentityProviderResource>`.
3. **No secret** — the app registration must not have a `WithSecret` password credential (throw `InvalidOperationException` at Configure); `clientId` and `tenantId` parameters must not be secret (throw `ArgumentException`). No Graph `addPassword`, no certificate.
4. **Provider** — uses Keycloak `providerId` `oidc-federated-assertion` (`KeycloakEntraIdProviderIds.FederatedAssertion`) via `AddIdentityProvider`; the Keycloak image ships this provider, which sends the workload token of `AZURE_FEDERATED_TOKEN_FILE` as `client_assertion`. Discovery endpoint `{instance}{tenantId}/v2.0/.well-known/openid-configuration`, tenant from the `tenantId` parameter or AppHost `Azure:TenantId`. A generic tenant (`common`, `organizations`, `consumers`, case-insensitive) is refused with `InvalidOperationException`, and so is a discovery document whose `issuer` contains `{tenantid}`: one provider per organization, restricted to its tenant (aspire#34, decision D-3 of hub#63).
5. **Deferred realm JSON** — initialize (run mode) resolves the client id (registration output or parameter) and the tenant, fetches the Entra OIDC discovery document, then sets IdP `config`: `clientId`, `defaultScope=openid profile email`, discovery flags/URL, resolved `authorizationUrl` / `tokenUrl` / `jwksUrl` / `issuer`, optional `userInfoUrl` / `logoutUrl`, `useJwksUrl` / `validateSignature` `true`, `pkceEnabled` `true`, `pkceMethod` `S256`. It never writes `clientSecret` nor `clientAuthMethod` (and removes them if present). Keycloak does not hydrate those URLs from `discoveryEndpoint` alone at login time.
6. **Email claim mappers** — at Configure (and re-asserted on initialize), writes realm `identityProviderMappers` for the IdP alias: `oidc-user-attribute-idp-mapper` claim `email` → user attribute `email`, and claim `preferred_username` → `email` (Workforce UPN fallback). Both use `syncMode=INHERIT`.
7. **Ordering** — a non-parented config gate (`KeycloakEntraIdConfigResource`, Aspire name `{idp.Name}-config`) `WaitFor`s the app registration (when the AppHost provisions it), then writes OIDC config into realm JSON; Keycloak `WaitFor`s the gate (Aspire forbids waiting on an `IResourceWithParent` descendant). The IdP itself remains the realm child returned by the API.
8. **Broker redirect** — when `brokerRedirectUri` is non-null, `AddWebApplication("{alias}-broker").WithRedirectUri(brokerRedirectUri)` on the app registration.

## Dependencies

- [`domain-glossary`](domain-glossary.md)
- [`keycloak-hosting`](keycloak-hosting.md) — `AddIdentityProvider` / **Keycloak identity provider**
- [`azure-entra-id`](azure-entra-id.md) — **Azure app registration resource**, **Entra ID instance**, **Entra ID password credential resource**, **Azure Entra ID web application**
- [`keycloak-provisioning-realm`](keycloak-provisioning-realm.md) — `IdentityProviderRepresentation`

## Out of scope

- Google or other non-Entra identity providers
- Identity provider mapper Admin UI / arbitrary claim mapping beyond email / preferred_username → email
- SAML federation
- Client secret or certificate authentication to Entra ID
- A provider open to every tenant (`common` / `organizations`): refused by design (aspire#34)
- Published realm config (client id and tenant placeholders) and the Keycloak workload identity: Kubernetes realm publication
- Owning Entra Graph Bicep or generic Keycloak client builders
- Live Azure/Graph in unit tests
- Sample AppHost under `tests/keycloak-entraid/` (unit tests only; saas **test AppHost** may smoke-wire)

## Acceptance criteria

- [x] Package `Neox.Aspire.Hosting.Keycloak.EntraId` under `src/hosting/Neox.Aspire.Hosting.Keycloak.EntraId/` (`IsPackable=true`, `net10.0`).
- [x] Projects listed in `Neox.Aspire.slnx`; `{paths.keycloakEntraId}` and `{aspire.packages.keycloakEntraId}` in `neox-rules.json`.
- [x] `AddEntraIdIdentityProvider` returns `IResourceBuilder<KeycloakIdentityProviderResource>` of type `oidc-federated-assertion` and refuses `WithSecret` on the registration and secret `clientId` / `tenantId` parameters.
- [x] Optional non-secret `tenantId` restricts the IdP to one tenant; overload with a non-secret `clientId` parameter.
- [x] Generic tenants (`common`, `organizations`, `consumers`) and a tenant-independent issuer are refused (aspire#34).
- [x] Realm IdP config has no `clientSecret` nor `clientAuthMethod`, and enables PKCE `S256`.
- [x] Initialize writes OIDC IdP config into realm JSON via a non-parented config gate; Keycloak `WaitFor`s the gate; the gate `WaitFor`s the registration.
- [x] Configure writes `identityProviderMappers` for `email` and `preferred_username` → user `email` (`oidc-user-attribute-idp-mapper`, `syncMode=INHERIT`).
- [x] Optional `brokerRedirectUri` registers an Entra web application child with that URI.
- [x] xUnit tests under `tests/keycloak-entraid/` (no live Azure/Graph).
- [x] Package README documents the API.

## Terminology

See [`domain-glossary.md`](domain-glossary.md).

## Implementation notes

| Item | Path / note |
|------|-------------|
| Shipping package | `src/hosting/Neox.Aspire.Hosting.Keycloak.EntraId/` |
| Package id | `Neox.Aspire.Hosting.Keycloak.EntraId` |
| Namespace | `Neox.Aspire.Hosting.Keycloak.EntraId` |
| Public API | `AddEntraIdIdentityProvider` (two overloads), `KeycloakEntraIdProviderIds.FederatedAssertion` |
| Config gate | `KeycloakEntraIdConfigResource` (`{idp.Name}-config`; non-parented; Keycloak `WaitFor`s it) |
| Unit tests | `tests/keycloak-entraid/` |
