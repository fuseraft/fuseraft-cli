using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>A Jupyter notebook (.ipynb) as cells: a readable view for the model, and cell edits that keep everything else.</summary>
public sealed class NotebookDocument
{
    private const int MaxOutputChars = 2_000;
    private readonly JsonObject _root;
    private readonly JsonArray _cells;

    private NotebookDocument(JsonObject root, JsonArray cells) { _root = root; _cells = cells; }

    public int Count => _cells.Count;

    /// <summary>Reads <paramref name="json"/>; null with <paramref name="error"/> when it isn't a notebook.</summary>
    public static NotebookDocument? Parse(string json, out string? error)
    {
        error = null;
        try
        {
            if (JsonNode.Parse(json) is JsonObject root && root["cells"] is JsonArray cells)
                return new(root, cells);
            error = "it has no \"cells\" array";
        }
        catch (JsonException ex) { error = $"it isn't valid JSON ({ex.Message})"; }
        return null;
    }

    /// <summary>The notebook for reading: each cell numbered with its type, source, and (shortened) outputs.</summary>
    public string Render(string name)
    {
        var language = _root["metadata"]?["kernelspec"]?["language"]?.GetValue<string>()
                    ?? _root["metadata"]?["language_info"]?["name"]?.GetValue<string>();
        var sb = new StringBuilder();
        sb.Append($"{name}: Jupyter notebook, {_cells.Count} cell{(_cells.Count == 1 ? "" : "s")}{(language is null ? "" : $", {language}")}. ");
        sb.AppendLine("This is a rendered view: change cells with edit_notebook (by index), not patch_file or write_file.");
        for (var i = 0; i < _cells.Count; i++)
        {
            var cell = _cells[i] as JsonObject;
            var type = cell?["cell_type"]?.GetValue<string>() ?? "?";
            var count = cell?["execution_count"] is JsonValue v && v.TryGetValue<int>(out var n) ? $", run {n}" : "";
            sb.AppendLine().AppendLine($"[{i}] {type}{count}");
            sb.AppendLine(Text(cell?["source"]).TrimEnd('\n'));
            if (cell?["outputs"] is JsonArray { Count: > 0 } outputs)
            {
                sb.AppendLine("--- output");
                foreach (var output in outputs.OfType<JsonObject>())
                    sb.AppendLine(Shorten(RenderOutput(output)));
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static string RenderOutput(JsonObject output)
    {
        switch (output["output_type"]?.GetValue<string>())
        {
            case "stream":
                return Text(output["text"]).TrimEnd('\n');
            case "error":
                return $"{output["ename"]?.GetValue<string>()}: {output["evalue"]?.GetValue<string>()}";
            case "execute_result" or "display_data":
                var data = output["data"] as JsonObject;
                if (data?["text/plain"] is { } plain) return Text(plain).TrimEnd('\n');
                var kinds = data?.Select(kv => kv.Key).ToList() ?? [];
                return kinds.Count == 0 ? "(empty output)" : $"[{string.Join(", ", kinds)} output not shown]";
            default:
                return "(output)";
        }
    }

    private static string Shorten(string text) =>
        text.Length <= MaxOutputChars ? text : text[..MaxOutputChars] + $"\n… ({text.Length - MaxOutputChars:N0} more characters)";

    // A notebook's text is a string or a list of lines.
    private static string Text(JsonNode? node) => node switch
    {
        JsonArray lines => string.Concat(lines.Select(l => l?.GetValue<string>() ?? "")),
        JsonValue value when value.TryGetValue<string>(out var s) => s,
        _ => "",
    };

    /// <summary>Replaces, inserts or deletes the cell at <paramref name="index"/>; returns an error, or null when done.</summary>
    public string? Edit(int index, string mode, string? source, string? cellType)
    {
        mode = mode.Trim().ToLowerInvariant();
        var type = string.IsNullOrWhiteSpace(cellType) ? null : cellType.Trim().ToLowerInvariant();
        if (type is not (null or "code" or "markdown" or "raw"))
            return $"cellType must be code, markdown or raw, not '{cellType}'.";
        switch (mode)
        {
            case "replace":
                if (index < 0 || index >= _cells.Count) return OutOfRange(index, _cells.Count - 1);
                if (source is null) return "replace needs source.";
                var cell = (JsonObject)_cells[index]!;
                var newType = type ?? cell["cell_type"]?.GetValue<string>() ?? "code";
                if (newType != cell["cell_type"]?.GetValue<string>())
                    _cells[index] = cell = NewCell(newType, cell["metadata"]?.DeepClone());
                cell["source"] = Lines(source);
                if (newType == "code")
                {
                    // Its outputs belonged to the old code.
                    cell["outputs"] = new JsonArray();
                    cell["execution_count"] = null;
                }
                return null;
            case "insert":
                if (index < 0 || index > _cells.Count) return OutOfRange(index, _cells.Count);
                if (source is null) return "insert needs source.";
                var inserted = NewCell(type ?? "code", null);
                inserted["source"] = Lines(source);
                _cells.Insert(index, inserted);
                return null;
            case "delete":
                if (index < 0 || index >= _cells.Count) return OutOfRange(index, _cells.Count - 1);
                _cells.RemoveAt(index);
                return null;
            default:
                return $"mode must be replace, insert or delete, not '{mode}'.";
        }
    }

    private static string OutOfRange(int index, int max) =>
        max < 0 ? $"Cell {index} doesn't exist: the notebook has no cells (insert at 0)." : $"Cell {index} doesn't exist: use 0 to {max}.";

    private JsonObject NewCell(string type, JsonNode? metadata)
    {
        var cell = new JsonObject { ["cell_type"] = type, ["metadata"] = metadata ?? new JsonObject() };
        if (type == "code")
        {
            cell["execution_count"] = null;
            cell["outputs"] = new JsonArray();
        }
        // nbformat 4.5 and later give every cell an id.
        if (_cells.OfType<JsonObject>().Any(c => c.ContainsKey("id")))
            cell["id"] = Guid.NewGuid().ToString("N")[..8];
        return cell;
    }

    // Jupyter keeps source as lines, each but the last ending in \n.
    private static JsonArray Lines(string source)
    {
        var text = source.Replace("\r\n", "\n");
        var parts = new JsonArray();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n') { parts.Add(text[start..(i + 1)]); start = i + 1; }
        if (start < text.Length) parts.Add(text[start..]);
        return parts;
    }

    /// <summary>The notebook as Jupyter writes it: one-space indent and a final newline.</summary>
    public string Serialize()
    {
        var json = _root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, IndentSize = 1, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return json + "\n";
    }
}
