using System.Text.Json;
using EmberOps.Agent.Model;
using EmberOps.Agent.Model.Replay;
using Microsoft.Extensions.AI;

namespace EmberOps.Agent.Tests.Model;

public sealed class ReplayTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "emberops-tests", Guid.NewGuid().ToString("N"));
    private readonly ReplayStore _store;

    public ReplayTests() => _store = new ReplayStore(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task Replay_ReturnsRecordedTurn_WithoutCallingTheRealClient()
    {
        var live = new StubChatClient(_ => ToolResponse("call_1", """{"word":"hello"}"""));
        var recorded = ModelTurn.FromResponse(
            await new RecordingChatClient(live, _store).GetResponseAsync(Messages(), Options()));

        var replayed = ModelTurn.FromResponse(
            await new ReplayChatClient(_store).GetResponseAsync(Messages(), Options()));

        Assert.Equal(1, live.Calls); // only the recording call reached the "network"
        var call = Assert.Single(replayed.ToolCalls);
        Assert.Equal("call_1", call.CallId);
        Assert.Equal("echo", call.Name);
        Assert.Equal("""{"word":"hello"}""", call.ArgumentsJson());
        Assert.Equal(ChatFinishReason.ToolCalls, replayed.FinishReason);
        Assert.Equal(recorded.FinishReason, replayed.FinishReason);
        Assert.Equal(recorded.Usage, replayed.Usage);
    }

    [Fact]
    public async Task Replay_MatchesEqualRequests_BuiltFromSeparateObjects()
    {
        // The agent rebuilds its prompt from scratch every step, so equal content must give an equal hash.
        await Record(Messages(), Options());

        var replayed = ModelTurn.FromResponse(
            await new ReplayChatClient(_store).GetResponseAsync(Messages(), Options()));

        Assert.Single(replayed.ToolCalls);
    }

    [Fact]
    public async Task Replay_Throws_WhenThePromptChanged_AndSavesTheMissedRequest()
    {
        await Record(Messages("Call the echo tool with the word hello."), Options());

        var ex = await Assert.ThrowsAsync<ReplayMissException>(() =>
            new ReplayChatClient(_store).GetResponseAsync(Messages("Call the echo tool with the word bye."), Options()));

        Assert.True(File.Exists(ex.MissPath));
        Assert.Contains("bye", File.ReadAllText(ex.MissPath));
    }

    [Fact]
    public async Task Replay_Misses_WhenOnlyTheReasoningEffortChanged()
    {
        // Same messages and tools, different effort: the model may answer differently, so it must not replay.
        await Record(Messages(), Options(ReasoningEffort.Low));

        await Assert.ThrowsAsync<ReplayMissException>(() =>
            new ReplayChatClient(_store).GetResponseAsync(Messages(), Options(ReasoningEffort.High)));
    }

    [Fact]
    public async Task Replay_Misses_WhenOnlyTheToolModeChanged()
    {
        await Record(Messages(), Options());

        var options = Options();
        options.ToolMode = ChatToolMode.RequireAny;

        await Assert.ThrowsAsync<ReplayMissException>(() =>
            new ReplayChatClient(_store).GetResponseAsync(Messages(), options));
    }

    [Fact]
    public async Task Replay_ReproducesAMultiStepConversation()
    {
        // Live run: step 1 asks for a tool, step 2 sends the result back. The live tool call ID is random.
        var liveId = "call_" + Guid.NewGuid().ToString("N")[..8];
        var live = new StubChatClient(messages => messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
            ? TextResponse("The echo tool returned: hello")
            : ToolResponse(liveId, """{"word":"hello"}"""));
        await RunConversation(new RecordingChatClient(live, _store));

        // Replay run: step 2's request contains the tool call ID that step 1's *replayed* answer produced.
        // It matches the recording only because the recorded ID came back unchanged.
        var reply = await RunConversation(new ReplayChatClient(_store));

        Assert.Equal("The echo tool returned: hello", reply.Text);
        Assert.Equal(2, live.Calls);
    }

    [Fact]
    public async Task Hash_IgnoresBookkeeping_ThatDiffersBetweenLiveAndReplayedMessages()
    {
        // A live response carries a message ID, a timestamp and the SDK object it came from; a replayed one doesn't.
        // None of that reaches the model, so it must not change the hash.
        await Record(Messages(), Options());

        var messages = Messages();
        messages[1].MessageId = "msg_123";
        messages[1].CreatedAt = DateTimeOffset.UtcNow;
        messages[1].RawRepresentation = new object();

        var replayed = ModelTurn.FromResponse(
            await new ReplayChatClient(_store).GetResponseAsync(messages, Options()));

        Assert.Single(replayed.ToolCalls);
    }

    [Fact]
    public async Task Hash_RefusesOptionsItCannotSee()
    {
        // RawRepresentationFactory is a delegate: whatever it sets on the wire is invisible to the hash.
        var options = Options();
        options.RawRepresentationFactory = _ => new object();

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            new ReplayChatClient(_store).GetResponseAsync(Messages(), options));
    }

    private static async Task<ModelTurn> RunConversation(IChatClient client)
    {
        var messages = Messages();
        var first = ModelTurn.FromResponse(await client.GetResponseAsync(messages, Options()));

        messages.Add(first.ToAssistantMessage());
        messages.AddRange(first.ToolCalls.Select(c =>
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(c.CallId, "hello")])));

        return ModelTurn.FromResponse(await client.GetResponseAsync(messages, Options()));
    }

    private Task<ChatResponse> Record(List<ChatMessage> messages, ChatOptions options) =>
        new RecordingChatClient(new StubChatClient(_ => ToolResponse("call_1", """{"word":"hello"}""")), _store)
            .GetResponseAsync(messages, options);

    private static List<ChatMessage> Messages(string user = "Call the echo tool with the word hello.") =>
    [
        new(ChatRole.System, "You are a test."),
        new(ChatRole.User, user),
    ];

    private static ChatOptions Options(ReasoningEffort effort = ReasoningEffort.Low) => new()
    {
        Reasoning = new ReasoningOptions { Effort = effort },
        MaxOutputTokens = 200,
        ToolMode = ChatToolMode.Auto,
        Tools =
        [
            AIFunctionFactory.CreateDeclaration(
                "echo",
                "Echo a word.",
                JsonElement.Parse("""{"type":"object","properties":{"word":{"type":"string"}},"required":["word"]}""")),
        ],
    };

    /// <summary>Shaped like the OpenAI adapter's output: arguments parsed into a dictionary of <see cref="JsonElement"/>.</summary>
    private static ChatResponse ToolResponse(string id, string arguments) =>
        new(new ChatMessage(ChatRole.Assistant,
            [
                FunctionCallContent.CreateFromParsedArguments(arguments, id, "echo",
                    json => JsonSerializer.Deserialize<Dictionary<string, object?>>(json)),
            ]))
        {
            FinishReason = ChatFinishReason.ToolCalls,
            Usage = new ModelUsage(120, 40, 25, 0).ToUsageDetails(),
        };

    private static ChatResponse TextResponse(string text) =>
        new(new ChatMessage(ChatRole.Assistant, text))
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new ModelUsage(150, 10, 0, 0).ToUsageDetails(),
        };

    /// <summary>Stands in for the real API. Counts calls so tests can prove replay never reached it.</summary>
    private sealed class StubChatClient(Func<IReadOnlyList<ChatMessage>, ChatResponse> respond) : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(respond(messages.ToList()));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
