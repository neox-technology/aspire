using Aspire.Hosting.ApplicationModel;
using Neox.Aspire.Hosting.Azure;

namespace Neox.Aspire.Hosting.Keycloak.EntraId;

internal sealed class KeycloakEntraIdIdentityProviderAnnotation : IResourceAnnotation {
    public required EntraIdInstance Instance { get; init; }

    /// <summary>App registration provisioned by the AppHost (client id from its output).</summary>
    public AzureEntraIdAppRegistrationResource? AppRegistration { get; init; }

    /// <summary>Non-secret client id of a registration managed outside the AppHost.</summary>
    public ParameterResource? ClientIdParameter { get; init; }

    /// <summary>Non-secret tenant that restricts the provider; falls back to <c>Azure:TenantId</c>.</summary>
    public ParameterResource? TenantIdParameter { get; init; }
}
