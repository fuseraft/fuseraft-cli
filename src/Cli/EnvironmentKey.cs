using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.KeyStore;

namespace fuseraft.Cli;

/// <summary>Starts a chat from a provider key in the environment (XAI_API_KEY…) when nothing usable is saved.</summary>
internal static class EnvironmentKey
{
    /// <summary>The model each provider key starts with, in the order they're looked for.</summary>
    internal static readonly (string EnvVar, string ModelId)[] Recommended =
    [
        ("ANTHROPIC_API_KEY",  "claude-sonnet-5-5"),
        ("OPENAI_API_KEY",     "gpt-6.2-sol"),
        ("XAI_API_KEY",        "grok-4.7"),
        ("GOOGLE_AI_API_KEY",  "gemini-helium"),
        ("MISTRAL_API_KEY",    "mistral-small-latest"),
        ("DEEPSEEK_API_KEY",   "deepseek-flash"),
    ];

    /// <summary>
    /// <paramref name="cfg"/> made usable with a key from the environment, and the variable it reads; null when there's
    /// none to use. A saved endpoint other than the provider's own keeps its key: the variable belongs to the vendor.
    /// </summary>
    internal static (UserConfig Config, string EnvVar)? Adopt(UserConfig? cfg, string? requestedModel, Func<string, string?> env)
    {
        var modelId = !string.IsNullOrWhiteSpace(requestedModel) ? requestedModel.Trim()
            : !string.IsNullOrWhiteSpace(cfg?.ModelId) ? cfg.ModelId
            : null;

        if (modelId is null)
        {
            foreach (var (envVar, id) in Recommended)
                if (!string.IsNullOrEmpty(env(envVar)))
                    return (new UserConfig { ModelId = id, ApiKeyEnvVar = envVar }, envVar);
            return null;
        }

        if (ChatClientFactory.DefaultKeyEnvVar(modelId) is not { } variable || string.IsNullOrEmpty(env(variable))) return null;
        if (!string.IsNullOrWhiteSpace(cfg?.Endpoint)
            && ProviderKeys.Origin(cfg.Endpoint) != ProviderKeys.Origin(ChatClientFactory.DefaultEndpointFor(modelId)))
            return null;

        var adopted = cfg ?? new UserConfig();
        adopted.ModelId      = modelId;
        adopted.ApiKeyEnvVar = variable;
        return (adopted, variable);
    }
}
