namespace fuseraft.Core.Models.Config;

/// <summary>
/// Runs the shell tools inside a container: one per session, the workspace mounted at its own path, removed at exit.
/// File tools stay in-process behind the path sandbox; only commands are isolated.
/// </summary>
public sealed record ShellContainerConfig
{
    /// <summary>Image to run. Empty picks one from the project's files: the .NET SDK, Node, Python, Go, Rust, or a general build image.</summary>
    public string? Image { get; init; }

    /// <summary>Give the container a network. Off by default, so commands can't download or send anything.</summary>
    public bool Network { get; init; }

    /// <summary><c>podman</c> or <c>docker</c>. Empty uses podman when it's installed, else docker.</summary>
    public string? Runtime { get; init; }
}
