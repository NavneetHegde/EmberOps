using EmberOps.Agent.Model;
using EmberOps.Agent.Model.Replay;
using OpenAI.Chat;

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
        var live = new StubModelClient(_ => ToolTurn("call_1", """{"word":"hello"}"""));
        var recorded = await new RecordingModelClient(live, _store).CompleteAsync(Messages(), Options(), default);

        var replayed = await new ReplayModelClient(_store).CompleteAsync(Messages(), Options(), default);

        Assert.Equal(1, live.Calls); // only the recording call reached the "network"
        var call = Assert.Single(replayed.ToolCalls);
        Assert.Equal("call_1", call.Id);
        Assert.Equal("echo", call.FunctionName);
        Assert.Equal("""{"word":"hello"}""", call.FunctionArguments.ToString());
        Assert.Equal(recorded.FinishReason, replayed.FinishReason);
        Assert.Equal(recorded.Usage, replayed.Usage);
    }

    [Fact]
    public async Task Replay_MatchesEqualRequests_BuiltFromSeparateObjects()
    {
        // The agent rebuilds its prompt from scratch every step, so equal content must give an equal hash.
        await Record(Messages(), Options());

        var replayed = await new ReplayModelClient(_store).CompleteAsync(Messages(), Options(), default);

        Assert.Single(replayed.ToolCalls);
    }

    [Fact]
    public async Task Replay_Throws_WhenThePromptChanged_AndSavesTheMissedRequest()
    {
        await Record(Messages("Call the echo tool with the word hello."), Options());

        var ex = await Assert.ThrowsAsync<ReplayMissException>(() =>
            new ReplayModelClient(_store).CompleteAsync(Messages("Call the echo tool with the word bye."), Options(), default));

        Assert.True(File.Exists(ex.MissPath));
        Assert.Contains("bye", File.ReadAllText(ex.MissPath));
    }

    [Fact]
    public async Task Replay_Misses_WhenOnlyTheReasoningEffortChanged()
    {
        // Same messages and tools, different effort: the model may answer differently, so it must not replay.
        await Record(Messages(), Options(ChatReasoningEffortLevel.Low));

        await Assert.ThrowsAsync<ReplayMissException>(() =>
            new ReplayModelClient(_store).CompleteAsync(Messages(), Options(ChatReasoningEffortLevel.High), default));
    }

    [Fact]
    public async Task Replay_ReproducesAMultiStepConversation()
    {
        // Live run: step 1 asks for a tool, step 2 sends the result back. The live tool call ID is random.
        var liveId = "call_" + Guid.NewGuid().ToString("N")[..8];
        var live = new StubModelClient(messages => messages.Any(m => m is ToolChatMessage)
            ? TextTurn("The echo tool returned: hello")
            : ToolTurn(liveId, """{"word":"hello"}"""));
        await RunConversation(new RecordingModelClient(live, _store));

        // Replay run: step 2's request contains the tool call ID that step 1's *replayed* answer produced.
        // It matches the recording only because the recorded ID came back unchanged.
        var reply = await RunConversation(new ReplayModelClient(_store));

        Assert.Equal("The echo tool returned: hello", reply.Text);
        Assert.Equal(2, live.Calls);
    }

    private static async Task<ModelTurn> RunConversation(IModelClient client)
    {
        var messages = Messages();
        var first = await client.CompleteAsync(messages, Options(), default);

        messages.Add(first.ToAssistantMessage());
        messages.AddRange(first.ToolCalls.Select(c => new ToolChatMessage(c.Id, "hello")));

        return await client.CompleteAsync(messages, Options(), default);
    }

    private Task<ModelTurn> Record(List<ChatMessage> messages, ChatCompletionOptions options) =>
        new RecordingModelClient(new StubModelClient(_ => ToolTurn("call_1", """{"word":"hello"}""")), _store)
            .CompleteAsync(messages, options, default);

    private static List<ChatMessage> Messages(string user = "Call the echo tool with the word hello.") =>
    [
        new SystemChatMessage("You are a test."),
        new UserChatMessage(user),
    ];

    private static ChatCompletionOptions Options(ChatReasoningEffortLevel? effort = null)
    {
        var options = new ChatCompletionOptions
        {
            ReasoningEffortLevel = effort ?? ChatReasoningEffortLevel.Low,
            MaxOutputTokenCount = 200,
        };
        options.Tools.Add(ChatTool.CreateFunctionTool(
            "echo",
            "Echo a word.",
            BinaryData.FromString("""{"type":"object","properties":{"word":{"type":"string"}},"required":["word"]}""")));
        return options;
    }

    private static ModelTurn ToolTurn(string id, string arguments) => new(
        [ChatToolCall.CreateFunctionToolCall(id, "echo", BinaryData.FromString(arguments))],
        null,
        ChatFinishReason.ToolCalls,
        new ModelUsage(120, 40, 25, 0));

    private static ModelTurn TextTurn(string text) =>
        new([], text, ChatFinishReason.Stop, new ModelUsage(150, 10, 0, 0));

    /// <summary>Stands in for the real API. Counts calls so tests can prove replay never reached it.</summary>
    private sealed class StubModelClient(Func<IReadOnlyList<ChatMessage>, ModelTurn> respond) : IModelClient
    {
        public int Calls { get; private set; }

        public Task<ModelTurn> CompleteAsync(IReadOnlyList<ChatMessage> messages, ChatCompletionOptions options, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(respond(messages));
        }
    }
}
