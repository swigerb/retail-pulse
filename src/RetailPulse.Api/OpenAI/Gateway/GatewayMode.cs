namespace RetailPulse.Api.OpenAI.Gateway;

/// <summary>
/// Whether the configured OpenAI endpoint is an APIM AI Gateway. Only <see cref="Apim"/> makes
/// <c>x-rp-gw-*</c> response headers trustworthy. Standalone gateways report native request IDs.
/// </summary>
public enum GatewayMode
{
    Direct = 0,
    Apim,
    AzureAIGateway,
}

public static class GatewayModeSettings
{
    public const string ConfigKey = "OpenAI:GatewayMode";

    /// <summary>Without explicit gateway configuration do not trust APIM policy headers.</summary>
    public static GatewayMode Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration[ConfigKey]?.Trim().ToLowerInvariant() switch
        {
            null or "" => GatewayMode.Direct,
            "apim" => GatewayMode.Apim,
            "direct" => GatewayMode.Direct,
            "azureaigateway" => GatewayMode.AzureAIGateway,
            _ => throw new InvalidOperationException($"Unsupported configuration value '{ConfigKey}'.")
        };
    }
}
