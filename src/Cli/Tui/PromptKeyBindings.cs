using System.Text.Json;
using fuseraft.Core;
using Terminal.Gui.Drivers;

namespace fuseraft.Cli.Tui;

/// <summary>
/// The prompt's keys: defaults, with any rebound in <c>~/.fuseraft/keybindings.json</c>
/// (<c>{ "newline": ["ctrl+j", "shift+enter"], "submit": "enter" }</c>). A bad entry keeps the default and is reported.
/// </summary>
internal sealed class PromptKeyBindings
{
    public static readonly string[] Actions = ["submit", "newline", "clearLine", "historyPrevious", "historyNext", "acceptSuggestion"];

    static readonly Dictionary<string, string[]> Defaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["submit"] = ["enter"],
        // Alt+Enter often arrives as Ctrl+Alt+M, since Enter is a carriage return; Ctrl+J, a line feed, as Ctrl+Enter.
        ["newline"] = ["shift+enter", "alt+enter", "ctrl+alt+m", "ctrl+enter", "ctrl+j"],
        ["clearLine"] = ["ctrl+u"],
        ["historyPrevious"] = ["up"],
        ["historyNext"] = ["down"],
        ["acceptSuggestion"] = ["tab", "enter"],
    };

    readonly Dictionary<string, HashSet<KeyCode>> _keys = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Problems { get; }

    public static string FilePath => Path.Combine(FuseraftPaths.GlobalRoot, "keybindings.json");

    PromptKeyBindings(Dictionary<string, string[]> chosen, List<string> problems)
    {
        foreach (var action in Actions)
            _keys[action] = [.. chosen[action].Select(k => Parse(k, out _)!.Value)];
        Problems = problems;
    }

    static PromptKeyBindings? _default;

    public static PromptKeyBindings Default => _default ??= Load(null);

    /// <summary>Reads <paramref name="json"/> (the file's text; null for none).</summary>
    public static PromptKeyBindings Load(string? json)
    {
        var chosen = new Dictionary<string, string[]>(Defaults, StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        if (json is null) return new(chosen, problems);
        Dictionary<string, JsonElement>? doc;
        try { doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (JsonException ex) { return new(chosen, [$"keybindings.json isn't valid JSON ({ex.Message}); using the default keys."]); }
        foreach (var (action, value) in doc ?? [])
        {
            var known = Actions.FirstOrDefault(a => a.Equals(action, StringComparison.OrdinalIgnoreCase));
            if (known is null) { problems.Add($"keybindings.json: unknown action '{action}' (use {string.Join(", ", Actions)})."); continue; }
            string[] keys = value.ValueKind switch
            {
                JsonValueKind.String => [value.GetString()!],
                JsonValueKind.Array => [.. value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)],
                _ => [],
            };
            var bad = keys.Select(k => (k, Error: Parse(k, out var e) is null ? e : null)).Where(x => x.Error is not null).ToList();
            if (keys.Length == 0 || bad.Count > 0)
            {
                problems.Add(keys.Length == 0
                    ? $"keybindings.json: {known} needs a key or a list of keys; keeping its default."
                    : $"keybindings.json: {known}: {string.Join("; ", bad.Select(b => b.Error))}; keeping its default.");
                continue;
            }
            chosen[known] = keys;
        }
        return new(chosen, problems);
    }

    /// <summary>The bindings in the file, or the defaults when there's none.</summary>
    public static PromptKeyBindings FromFile()
    {
        try { return File.Exists(FilePath) ? Load(File.ReadAllText(FilePath)) : Default; }
        catch (IOException ex) { return new(new(Defaults, StringComparer.OrdinalIgnoreCase), [$"Couldn't read keybindings.json: {ex.Message}"]); }
    }

    public bool Is(string action, KeyCode key) => _keys.TryGetValue(action, out var keys) && keys.Contains(key);

    static readonly Dictionary<string, KeyCode> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = KeyCode.Enter, ["return"] = KeyCode.Enter, ["tab"] = KeyCode.Tab, ["esc"] = KeyCode.Esc, ["escape"] = KeyCode.Esc,
        ["space"] = KeyCode.Space, ["backspace"] = KeyCode.Backspace, ["delete"] = KeyCode.Delete, ["insert"] = KeyCode.Insert,
        ["up"] = KeyCode.CursorUp, ["down"] = KeyCode.CursorDown, ["left"] = KeyCode.CursorLeft, ["right"] = KeyCode.CursorRight,
        ["home"] = KeyCode.Home, ["end"] = KeyCode.End, ["pageup"] = KeyCode.PageUp, ["pagedown"] = KeyCode.PageDown,
        ["f1"] = KeyCode.F1, ["f2"] = KeyCode.F2, ["f3"] = KeyCode.F3, ["f4"] = KeyCode.F4, ["f5"] = KeyCode.F5, ["f6"] = KeyCode.F6,
        ["f7"] = KeyCode.F7, ["f8"] = KeyCode.F8, ["f9"] = KeyCode.F9, ["f10"] = KeyCode.F10, ["f11"] = KeyCode.F11, ["f12"] = KeyCode.F12,
    };

    /// <summary>"ctrl+alt+shift+&lt;key&gt;" as a key code; null with <paramref name="error"/> when it isn't one.</summary>
    internal static KeyCode? Parse(string text, out string? error)
    {
        error = null;
        var parts = text.Trim().ToLowerInvariant().Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Any(p => p.Length == 0)) { error = $"'{text}' isn't a key"; return null; }
        KeyCode code;
        var key = parts[^1];
        if (Named.TryGetValue(key, out var named)) code = named;
        else if (key.Length == 1 && key[0] is >= 'a' and <= 'z') code = (KeyCode)char.ToUpperInvariant(key[0]);
        else if (key.Length == 1 && key[0] is >= '0' and <= '9') code = (KeyCode)key[0];
        else { error = $"'{key}' in '{text}' isn't a key name"; return null; }
        foreach (var modifier in parts[..^1])
        {
            switch (modifier)
            {
                case "ctrl" or "control": code |= KeyCode.CtrlMask; break;
                case "alt" or "meta" or "option": code |= KeyCode.AltMask; break;
                case "shift": code |= KeyCode.ShiftMask; break;
                default: error = $"'{modifier}' in '{text}' isn't ctrl, alt or shift"; return null;
            }
        }
        return code;
    }
}
