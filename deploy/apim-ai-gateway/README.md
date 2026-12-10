# Existing-APIM attach-ons

This directory does not create an Azure API Management (APIM) service or the separate **Azure AI Gateway** resource. If you want the standalone gateway, use its [operator guide](../../docs/standalone-ai-gateway-operator-guide.md).

The azd-managed gateway now lives in:

- `infra/modules/apim.bicep`
- `infra/modules/apim-openai-api.bicep`

The remaining file here (`a2a-api.bicep`) is an optional attach-on for wiring an extra API onto an **already-existing** APIM instance in a separate workflow.
