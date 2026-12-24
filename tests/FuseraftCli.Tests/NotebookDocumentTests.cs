using System.Text.Json.Nodes;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

public sealed class NotebookDocumentTests : IDisposable
{
    private const string Notebook = """
        {
         "cells": [
          { "cell_type": "markdown", "id": "a1", "metadata": {}, "source": ["# Title\n", "Intro"] },
          { "cell_type": "code", "id": "b2", "execution_count": 3, "metadata": {"tags": ["x"]},
            "outputs": [
              { "output_type": "stream", "name": "stdout", "text": ["hello\n"] },
              { "output_type": "display_data", "data": { "image/png": "iVBOR..." }, "metadata": {} },
              { "output_type": "error", "ename": "ValueError", "evalue": "bad", "traceback": [] }
            ],
            "source": "print('hello')" }
         ],
         "metadata": { "kernelspec": { "language": "python", "name": "python3" } },
         "nbformat": 4, "nbformat_minor": 5
        }
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("fuseraft-nb-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static NotebookDocument Doc() => NotebookDocument.Parse(Notebook, out _)!;

    [Fact]
    public void Render_NumbersCellsAndShowsOutputs()
    {
        var view = Doc().Render("demo.ipynb");
        Assert.Contains("2 cells, python", view);
        Assert.Contains("[0] markdown\n# Title\nIntro", view);
        Assert.Contains("[1] code, run 3\nprint('hello')\n--- output\nhello", view);
        Assert.Contains("[image/png output not shown]", view);
        Assert.Contains("ValueError: bad", view);
        Assert.Contains("edit_notebook", view);
    }

    [Fact]
    public void NotANotebook_IsReported()
    {
        Assert.Null(NotebookDocument.Parse("{\"a\":1}", out var error));
        Assert.Contains("no \"cells\"", error);
        Assert.Null(NotebookDocument.Parse("not json", out error));
        Assert.Contains("isn't valid JSON", error);
    }

    [Fact]
    public void Replace_ClearsCodeOutputs_AndKeepsMetadata()
    {
        var doc = Doc();
        Assert.Null(doc.Edit(1, "replace", "x = 1\nprint(x)", null));
        var cell = JsonNode.Parse(doc.Serialize())!["cells"]![1]!;
        Assert.Equal("x = 1\n", cell["source"]![0]!.GetValue<string>());
        Assert.Equal("print(x)", cell["source"]![1]!.GetValue<string>());
        Assert.Empty(cell["outputs"]!.AsArray());
        Assert.Null(cell["execution_count"]);
        Assert.Equal("x", cell["metadata"]!["tags"]![0]!.GetValue<string>());
        Assert.Equal("b2", cell["id"]!.GetValue<string>());
    }

    [Fact]
    public void Replace_CanChangeTheType()
    {
        var doc = Doc();
        Assert.Null(doc.Edit(1, "replace", "Now prose", "markdown"));
        var cell = JsonNode.Parse(doc.Serialize())!["cells"]![1]!.AsObject();
        Assert.Equal("markdown", cell["cell_type"]!.GetValue<string>());
        Assert.False(cell.ContainsKey("outputs"));
    }

    [Fact]
    public void InsertAndDelete_ByIndex_WithIdsWhenTheNotebookUsesThem()
    {
        var doc = Doc();
        Assert.Null(doc.Edit(2, "insert", "import os", null));
        Assert.Null(doc.Edit(0, "insert", "Preface", "markdown"));
        Assert.Equal(4, doc.Count);
        var cells = JsonNode.Parse(doc.Serialize())!["cells"]!.AsArray();
        Assert.Equal("Preface", cells[0]!["source"]![0]!.GetValue<string>());
        Assert.Equal("code", cells[3]!["cell_type"]!.GetValue<string>());
        Assert.NotNull(cells[3]!["id"]);

        Assert.Null(doc.Edit(0, "delete", null, null));
        Assert.Equal(3, doc.Count);
    }

    [Fact]
    public void BadEdits_AreErrors()
    {
        var doc = Doc();
        Assert.Contains("use 0 to 1", doc.Edit(5, "replace", "x", null));
        Assert.Contains("use 0 to 2", doc.Edit(3, "insert", "x", null));
        Assert.Contains("needs source", doc.Edit(0, "replace", null, null));
        Assert.Contains("mode must be", doc.Edit(0, "move", "x", null));
        Assert.Contains("cellType must be", doc.Edit(0, "replace", "x", "python"));
    }

    [Fact]
    public void Serialize_UsesJupytersLayout_AndKeepsUnicode()
    {
        var doc = Doc();
        doc.Edit(0, "replace", "café ✓", null);
        var text = doc.Serialize();
        Assert.StartsWith("{\n \"cells\": [", text);
        Assert.EndsWith("}\n", text);
        Assert.Contains("café ✓", text);
    }

    [Fact]
    public async Task Plugin_ReadsTheView_AndEditsWithApproval()
    {
        var path = Path.Combine(_dir, "demo.ipynb");
        File.WriteAllText(path, Notebook);
        string? approvedAction = null;
        var plugin = new FileSystemPlugin(sandboxRoot: _dir,
            approveWrite: (action, _, _, _) => { approvedAction = action; return Task.FromResult(true); });

        Assert.Contains("[1] code, run 3", await plugin.ReadFileAsync(path));
        Assert.Contains("Inserted cell 2", await plugin.EditNotebookAsync(path, 2, "print(2)", "insert"));
        Assert.Equal("edit_notebook", approvedAction);
        Assert.Contains("[2] code\nprint(2)", await plugin.ReadFileAsync(path));
        Assert.Contains("isn't a notebook", await plugin.EditNotebookAsync(Path.Combine(_dir, "x.py"), 0, "y"));

        var denied = new FileSystemPlugin(sandboxRoot: _dir, approveWrite: (_, _, _, _) => Task.FromResult(false));
        Assert.Contains("blocked", await denied.EditNotebookAsync(path, 0, null, "delete"));
        Assert.Equal(3, NotebookDocument.Parse(File.ReadAllText(path), out _)!.Count);
    }
}
