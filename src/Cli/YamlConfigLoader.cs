using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace fuseraft.Cli;

/// <summary>Checks and converts YAML team files to JSON for the team loader.</summary>
internal static class YamlConfigLoader
{
    /// <summary>
    /// Returns true if <paramref name="path"/> has a .yaml or .yml extension.
    /// </summary>
    internal static bool IsYamlPath(string path) =>
        path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".yml",  StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Parses <paramref name="yamlContent"/> and throws
    /// <see cref="YamlDotNet.Core.YamlException"/> if the syntax is invalid.
    /// </summary>
    internal static void ValidateSyntax(string yamlContent)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(NullNamingConvention.Instance)
            .Build();

        // Deserialising to object is sufficient to surface parse errors.
        deserializer.Deserialize<object>(yamlContent);
    }

    // ---------------------------------------------------------------------------
    // Internal helpers
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Converts a YAML string to a JSON string by round-tripping through YamlDotNet's
    /// object graph and the built-in JSON-compatible serializer.
    /// </summary>
    internal static string ConvertYamlToJson(string yaml)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(NullNamingConvention.Instance)
            .WithAttemptingUnquotedStringTypeDeserialization()
            .Build();

        var graph = deserializer.Deserialize<object>(yaml);

        var serializer = new SerializerBuilder()
            .JsonCompatible()
            .Build();

        return serializer.Serialize(graph);
    }
}
