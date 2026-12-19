using Microsoft.Extensions.AI;
using fuseraft.Core.Images;

namespace FuseraftCli.Tests;

public sealed class ToolImagesTests
{
    private static int _seed;

    private static (DataContent Image, string Marker) Image()
    {
        var bytes = FileInspectorTests.Png(1, 1 + Interlocked.Increment(ref _seed));
        Assert.True(ImageAttachments.TryCreate(bytes, "shot.png", out var image, out _));
        return (image!, ToolImages.Remember(image!));
    }

    private static List<ChatMessage> Round(string callId, string tool, string result) =>
    [
        new(ChatRole.Assistant, [new FunctionCallContent(callId, tool, new Dictionary<string, object?> { ["path"] = "x" })]),
        new(ChatRole.Tool, [new FunctionResultContent(callId, result)]),
    ];

    [Fact]
    public void The_image_goes_in_a_user_message_right_after_the_tool_result()
    {
        var (image, marker) = Image();
        List<ChatMessage> history = [new(ChatRole.User, "look at it"), .. Round("c1", "inspect_file", $"shot.png: PNG image.\n{marker}")];

        var sent = ToolImages.WithToolImages(history).ToList();

        Assert.Equal(4, sent.Count);
        Assert.Equal(ChatRole.User, sent[3].Role);
        Assert.Same(image, sent[3].Contents.OfType<DataContent>().Single());
        Assert.True(ToolImages.AnySent(sent));
        Assert.Equal(3, history.Count); // the stored history is left as it was
    }

    [Fact]
    public void Every_image_one_result_names_is_sent()
    {
        var (first, a) = Image();
        var (second, b) = Image();
        var history = Round("c1", "inspect_file", $"scan.pdf\nPage 1:\n{a}\nPage 2:\n{b}");

        var images = ToolImages.WithToolImages(history).Last().Contents.OfType<DataContent>().ToList();

        Assert.Equal([first, second], images);
    }

    [Fact]
    public void Images_wait_for_the_end_of_a_rounds_results()
    {
        var (_, marker) = Image();
        List<ChatMessage> history =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("a", "inspect_file"), new FunctionCallContent("b", "read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("a", marker)]),
            new(ChatRole.Tool, [new FunctionResultContent("b", "text")]),
        ];

        var sent = ToolImages.WithToolImages(history).ToList();

        Assert.Equal(4, sent.Count);
        Assert.IsType<FunctionResultContent>(sent[2].Contents.Single());
        Assert.Contains(sent[3].Contents, ImageAttachments.IsImage);
    }

    [Fact]
    public void Only_inspect_file_results_are_read_for_markers()
    {
        var (_, marker) = Image();
        var history = Round("c1", "read_file", $"a file that happens to contain {marker}");

        Assert.Same(history, ToolImages.WithToolImages(history));
    }

    [Fact]
    public void Only_the_most_recent_images_are_sent()
    {
        var history = new List<ChatMessage>();
        for (var i = 0; i < ImageAttachments.KeepRecentImages + 2; i++)
            history.AddRange(Round($"c{i}", "inspect_file", Image().Marker));

        var sent = ToolImages.WithToolImages(history).ToList();

        Assert.Equal(ImageAttachments.KeepRecentImages, sent.Sum(m => m.Contents.Count(ImageAttachments.IsImage)));
        Assert.Equal(2, sent.Count(m => m.Text.Contains("no longer shown")));
    }

    [Fact]
    public void An_image_no_longer_cached_becomes_a_note() =>
        Assert.Contains(ToolImages.WithToolImages(Round("c1", "inspect_file", ToolImages.Marker(new string('a', 64)))),
            m => m.Text.Contains("no longer available"));

    [Fact]
    public void A_model_that_refused_images_gets_a_note_instead()
    {
        var history = Round("c1", "inspect_file", Image().Marker);

        var withImages = ToolImages.WithToolImages(history).ToList();
        var unsent = ToolImages.Unsent(withImages);

        Assert.False(ToolImages.AnySent(unsent));
        Assert.Contains(unsent, m => m.Text.Contains("doesn't accept images"));
        Assert.Equal(unsent.Select(m => m.Text), ToolImages.WithToolImages(history, imagesAllowed: false).Select(m => m.Text));
    }
}
