using fuseraft.Core.Models.Config;

namespace fuseraft.Cli.Commands;

/// <summary>Why a chat can't start without the setup wizard, named exactly: no file, an unreadable one, no model, or no key.</summary>
internal static class SetupReason
{
    /// <summary>
    /// The sentence to show; <paramref name="config"/> is what was loaded from <paramref name="configPath"/>, or null.
    /// <paramref name="keyStoreName"/> is null when there's no OS keychain to keep a key in.
    /// </summary>
    public static string Describe(UserConfig? config, string configPath, string? keyStoreName)
    {
        if (config is null)
            return File.Exists(configPath)
                ? $"Couldn't read {configPath}: it isn't valid JSON."
                : $"No configuration found at {configPath}.";

        if (string.IsNullOrWhiteSpace(config.ModelId))
            return $"No model is set in {configPath}.";

        var target  = Origin(config.Endpoint) ?? (string.IsNullOrWhiteSpace(config.Provider) ? "the provider" : config.Provider);
        var envVar  = config.ApiKeyEnvVar.Trim();
        var stored  = keyStoreName is null ? "there's no OS keychain to store one in" : $"none is stored in {keyStoreName}";
        var envPart = envVar.Length > 0 ? $", and {envVar} isn't set" : string.Empty;
        return $"No API key for {target}: {stored}{envPart}.";
    }

    /// <summary>What to do about it where nobody can answer the wizard's questions.</summary>
    public static string Fix(UserConfig? config, string configPath, bool keychainAvailable)
    {
        if (config is null && File.Exists(configPath))
            return "Fix the file, or move it aside and run fuseraft repl in a terminal to set one up.";
        if (config is null || string.IsNullOrWhiteSpace(config.ModelId))
            return "Run fuseraft repl in a terminal to set one up.";
        return keychainAvailable
            ? "Store a key with FUSERAFT_API_KEY=<key> fuseraft keychain --set, or run fuseraft repl in a terminal to set one up."
            : "Put the key in an environment variable and name it with fuseraft settings set provider.apiKeyEnvVar <VAR>.";
    }

    private static string? Origin(string endpoint) =>
        Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : null;
}
