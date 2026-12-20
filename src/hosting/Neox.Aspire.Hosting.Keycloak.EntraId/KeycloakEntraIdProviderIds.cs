namespace Neox.Aspire.Hosting.Keycloak.EntraId;

/// <summary>
/// Keycloak identity provider types used by this package.
/// </summary>
public static class KeycloakEntraIdProviderIds {

    /// <summary>
    /// OIDC provider that authenticates to Entra ID with a federated assertion: it sends, as
    /// <c>client_assertion</c>, the workload token read from <c>AZURE_FEDERATED_TOKEN_FILE</c>
    /// (audience <c>api://AzureADTokenExchange</c>) instead of a client secret. The Keycloak image
    /// must ship this provider.
    /// </summary>
    public const string FederatedAssertion = "oidc-federated-assertion";
}
