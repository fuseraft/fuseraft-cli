using System.Text.Json;

namespace fuseraft.Core.Models.Agents;

/// <summary>
/// Configures an agent that is another program speaking the Agent Client Protocol (ACP) over stdio, such as
/// Claude Code (through its ACP adapter), Codex or Gemini CLI. fuseraft starts it, sends it each turn, answers its
/// permission requests with fuseraft's own policy, and serves the file and terminal requests its tools allow.
/// </summary>
public record AcpAgentConfig
{
    /// <summary>The program to start, found on PATH or given as a path.</summary>
    public string Command { get; init; } = string.Empty;

    /// <summary>Arguments passed to <see cref="Command"/>.</summary>
    public List<string> Args { get; init; } = [];

    /// <summary>Environment variables set for the program; values support <c>${ENV_VAR}</c>.</summary>
    public Dictionary<string, string> Env { get; init; } = [];

    /// <summary>Sent as <c>_meta</c> on <c>session/new</c>, for options a particular agent reads (an adapter's settings, say).</summary>
    public JsonElement? SessionMeta { get; init; }

    /// <summary>
    /// The session mode to switch to once started (<c>session/set_mode</c>). Unset, fuseraft leaves a mode that asks before
    /// acting as it is and moves one that approves on its own (auto, bypassPermissions, acceptEdits) to an asking one.
    /// </summary>
    public string? Mode { get; init; }

    /// <summary>
    /// <c>os</c> (the default) runs the program in the operating system's sandbox (bubblewrap on Linux, Seatbelt on macOS):
    /// files under a deny rule and credential folders are hidden from it, and it writes only to the workspace, its own state
    /// folders and <see cref="Writable"/>. <c>none</c> runs it unsandboxed. Added in v1.56.0.
    /// </summary>
    public string Sandbox { get; init; } = "os";

    /// <summary>More files or folders the sandboxed program may write to (<c>~</c> is home), beyond the workspace and its own state folders.</summary>
    public List<string> Writable { get; init; } = [];

    /// <summary>The longest one turn may take before it is cancelled.</summary>
    public int TimeoutSeconds { get; init; } = 1800;
}
