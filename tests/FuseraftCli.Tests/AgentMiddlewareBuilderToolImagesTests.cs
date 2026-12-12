using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Core.Images;
using fuseraft.Core.Models.Agents;
using fuseraft.Infrastructure.Agents;

namespace FuseraftCli.Tests;

/// <summary>An image inspect_file opened reaches the model after the tool result, and a model that takes no images stops getting them.</summary>
public sealed class AgentMiddlewareBuilderToolImagesTests
{
    private sealed class Provider(bool acceptsImages) : IChatClient
    {
        public readonly List<List<ChatMessage>> Requests = [];

        private void Check(IEnumerable<ChatMessage> messages)
        {
            var list = messages.ToList();
            Requests.Add(list);
            if (!acceptsImages && list.Any(m => m.Contents.Any(ImageAttachments.IsImage)))
                throw new InvalidOperationException("Image inputs are not supported by this model.");
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Check(messages);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Check(messages);
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ok")] };
        }

        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
    }

    private static IChatClient Build(IChatClient inner) =>
        new AgentMiddlewareBuilder(NullLogger.Instance, changeTracker: null, securityConfig: null, governanceKernel: null, new AdaptiveTrimTracker())
            .BuildMiddlewareChain(
                chatClient: inner, config: new AgentConfig { Name = "a", Model = new() { ModelId = "m" } }, chatOptions: null,
                maxContextChars: 0, maxInTurnChars: 0, maxInTurnToolPairs: 0, toolSchemaChars: 0, maxPayloadBytes: 0, hasHandoff: false);

    private static List<ChatMessage> History()
    {
        Assert.True(ImageAttachments.TryCreate(FileInspectorTests.Png(4, 4), "banner.png", out var image, out _));
        return
        [
            new(ChatRole.User, "look at the banner"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "inspect_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", $"banner.png: PNG image, 4×4.\n{ToolImages.Remember(image!)}")]),
        ];
    }

    private static async Task<string> Send(IChatClient client, List<ChatMessage> history, bool streaming) => streaming
        ? string.Concat(await client.GetStreamingResponseAsync(history).Select(u => u.Text).ToListAsync())
        : (await client.GetResponseAsync(history)).Text;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_model_that_takes_images_gets_the_image_after_the_result(bool streaming)
    {
        var provider = new Provider(acceptsImages: true);

        Assert.Equal("ok", await Send(Build(provider), History(), streaming));

        var request = provider.Requests.Single();
        Assert.Equal(ChatRole.User, request[^1].Role);
        Assert.Contains(request[^1].Contents, ImageAttachments.IsImage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_model_that_refuses_images_is_asked_again_with_a_note_and_never_sent_one_again(bool streaming)
    {
        var provider = new Provider(acceptsImages: false);
        var client = Build(provider);

        Assert.Equal("ok", await Send(client, History(), streaming));
        Assert.Equal("ok", await Send(client, History(), streaming));

        Assert.Equal(3, provider.Requests.Count);
        Assert.Contains(provider.Requests[1], m => m.Text.Contains("doesn't accept images"));
        Assert.DoesNotContain(provider.Requests[2], m => m.Contents.Any(ImageAttachments.IsImage));
    }

    [Fact]
    public void Only_a_client_error_naming_images_counts_as_refusing_them()
    {
        Assert.True(AgentMiddlewareBuilder.IsImageRejection(new InvalidOperationException("Image inputs are not supported by this model.")));
        Assert.False(AgentMiddlewareBuilder.IsImageRejection(new InvalidOperationException("prompt is too long")));
        Assert.False(AgentMiddlewareBuilder.IsImageRejection(
            new HttpRequestException("image service unavailable", null, System.Net.HttpStatusCode.TooManyRequests)));
    }
}
