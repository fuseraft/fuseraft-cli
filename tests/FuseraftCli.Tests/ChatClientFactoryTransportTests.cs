using fuseraft.Core.Models;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Chat;

namespace FuseraftCli.Tests;

/// <summary>
/// Ollama is built on its own HttpClient, so the shared client's request timeout has to be applied to it
/// separately — otherwise OllamaSharp's 100 s default times out a slow local model.
/// </summary>
public sealed class ChatClientFactoryTransportTests
{
    private static readonly ModelConfig Ollama = new()
    {
        ModelId = "llama3:latest", Provider = "ollama", Endpoint = "http://localhost:11434",
    };

    [Fact]
    public void Ollama_ConfiguredRequestTimeout_IsApplied()
    {
        using var factory = new ChatClientFactory(transport: TransportOptions.From(new UserConfig { RequestTimeoutSeconds = 900 }));

        using var _ = factory.Create(Ollama) as IDisposable;

        var client = Assert.Single(factory.OllamaHttpClients);
        Assert.Equal(TimeSpan.FromSeconds(900), client.Timeout);
        Assert.Equal(new Uri("http://localhost:11434"), client.BaseAddress);
    }

    // OllamaSharp's own 100 s can run out while Ollama reads a long prompt on a CPU, before it sends anything back.
    [Fact]
    public void Ollama_UnsetRequestTimeout_UsesTheSameDefaultAsEveryProvider()
    {
        using var factory = new ChatClientFactory();

        using var _ = factory.Create(Ollama) as IDisposable;

        Assert.Equal(TimeSpan.FromSeconds(TransportOptions.DefaultRequestTimeoutSeconds), Assert.Single(factory.OllamaHttpClients).Timeout);
    }

    [Fact]
    public void Ollama_EndpointWithV1_IsCalledAtItsRoot()
    {
        using var factory = new ChatClientFactory();

        using var _ = factory.Create(Ollama with { Endpoint = "http://localhost:11434/v1/" }) as IDisposable;

        Assert.Equal(new Uri("http://localhost:11434"), Assert.Single(factory.OllamaHttpClients).BaseAddress);
    }

    [Fact]
    public void Dispose_ReleasesTheOllamaHttpClients()
    {
        var factory = new ChatClientFactory();
        factory.Create(Ollama);
        var client = Assert.Single(factory.OllamaHttpClients);

        factory.Dispose();

        Assert.Throws<ObjectDisposedException>(() => client.Timeout = TimeSpan.FromSeconds(5));
    }

    // A server that accepts every connection and hangs up — the failure the retry layers exist for.
    private static async Task<int> AttemptsMadeAsync(TransportOptions transport)
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var accepted = 0;
        var accepting = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var c = await listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref accepted);
                }
            }
            catch (Exception) { /* listener stopped */ }
        });

        using var factory = new ChatClientFactory(transport: transport);
        using var client = factory.Create(new ModelConfig
        {
            ModelId  = "gpt-4o-mini", Provider = "openai", ApiKey = "sk-test",
            Endpoint = $"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}/v1",
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await Assert.ThrowsAnyAsync<Exception>(() =>
            client.GetResponseAsync([new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hi")], cancellationToken: cts.Token));

        listener.Stop();
        await accepting;
        return accepted;
    }

    [Fact]
    public async Task ZeroRetriesConfigured_MeansExactlyOneAttempt_NotTheSdksOwnRetriesStackedOnTop()
    {
        var attempts = await AttemptsMadeAsync(TransportOptions.From(new UserConfig { MaxRetries = 0 }));

        Assert.Equal(1, attempts);
    }

    // Built directly rather than through TransportOptions.From, so nothing marks the retry budget
    // as "configured" — the path that used to leave the SDK's own 3 retries stacked on top.
    [Fact]
    public async Task ZeroRetriesByDefaultConstruction_StillMeansExactlyOneAttempt()
    {
        var attempts = await AttemptsMadeAsync(new TransportOptions { MaxRetries = 0 });

        Assert.Equal(1, attempts);
    }
}
