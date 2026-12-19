using System.Text.Json;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// The image the shell container runs: the configured one, else the project's dev container image, else a general
/// image. fuseraft knows no languages; a project says what it needs through a standard its tools already maintain.
/// </summary>
internal static class SandboxImages
{
    internal const string General = "docker.io/library/buildpack-deps:bookworm";

    private static readonly string[] DevContainerFiles = [".devcontainer/devcontainer.json", ".devcontainer.json"];

    private static readonly JsonDocumentOptions JsonC = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The image for <paramref name="workspace"/>, why it was chosen, and whether it is the general fallback.</summary>
    public static (string Image, string Reason, bool IsGeneral) Choose(string? configured, string workspace)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return (Qualify(configured.Trim()), "configured", false);

        foreach (var relative in DevContainerFiles)
        {
            var path = Path.Combine(workspace, relative);
            if (!File.Exists(path)) continue;
            switch (DevContainerImage(path))
            {
                case { } image: return (Qualify(image), relative, false);
                case null:      return (General, $"{relative} names no image; a dev container built from a Dockerfile or Compose isn't supported", true);
            }
        }
        return (General, "no image configured and no dev container", true);
    }

    /// <summary>A short name as docker reads it, since rootless podman won't guess a registry without a terminal to ask on.</summary>
    internal static string Qualify(string image)
    {
        var slash = image.IndexOf('/');
        if (slash < 0) return $"docker.io/library/{image}";
        var first = image[..slash];
        return first.Contains('.') || first.Contains(':') || first == "localhost" ? image : $"docker.io/{image}";
    }

    private static string? DevContainerImage(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), JsonC);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("image", out var image)
                && image.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(image.GetString())
                ? image.GetString()!.Trim()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
