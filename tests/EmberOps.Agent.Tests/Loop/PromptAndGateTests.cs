using System.Text.Json;
using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Agent.Model;
using EmberOps.Agent.Model.Replay;
using EmberOps.Agent.Prompting;
using EmberOps.Agent.Tools;
using EmberOps.Redaction;
using Microsoft.Extensions.AI;

namespace EmberOps.Agent.Tests.Loop;

public sealed class PromptBuilderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("emberops-prompt-").FullName;
    private readonly CaseStore _store;

    public PromptBuilderTests() => _store = new CaseStore(_dir);

    [Fact]
    public void LastThreeSteps_AreCompletePairs_OlderStepsGoToTheLedger()
    {
        var cf = CaseWithSteps(5, callsPerStep: 2);
        cf.Limits.FullSteps = 3;

        var build = new PromptBuilder(_store).Build(cf, []);

        Assert.Equal(3, build.FullSteps);
        Assert.Equal(2, build.LedgerSteps);
        AssertEveryCallIsAnsweredOnce(build.Messages);
        Assert.Contains(build.Messages, m => m.Role == ChatRole.User && m.Text.StartsWith("## Earlier steps", StringComparison.Ordinal));
        Assert.Equal(3, build.Messages.Count(m => m.Role == ChatRole.Assistant));
    }

    [Fact]
    public void HypothesisOnlySteps_DontPushReadsOutOfView()
    {
        // read, read, read, update_hypotheses: all three reads stay in full alongside the update.
        static Step Read(int n) => new(n, [new StepCall($"c{n}", "get_method", "{}", "read", null)], null);
        Step[] steps = [Read(1), Read(2), Read(3), new(4, [new StepCall("c4", InvestigationTools.UpdateHypotheses, "{}", "updated", null)], null)];

        Assert.Equal(4, PromptBuilder.FullStepCount(steps, 3));
        Assert.Equal(3, PromptBuilder.FullStepCount(steps[..3], 3));
        Assert.Equal(0, PromptBuilder.FullStepCount([], 3));
    }

    [Fact]
    public void OverTheTokenCap_FoldsOldestFullStepsIntoTheLedger()
    {
        var cf = CaseWithSteps(4, callsPerStep: 1, resultChars: 20_000);
        cf.Limits.MaxInputTokens = 15_000; // room for about two 20K-char results

        var build = new PromptBuilder(_store).Build(cf, []);

        Assert.True(build.FullSteps < 3);
        Assert.True(build.EstimatedTokens <= 15_000);
        AssertEveryCallIsAnsweredOnce(build.Messages);
    }

    [Fact]
    public void StablePrefix_IsIdenticalAcrossSteps()
    {
        var a = new PromptBuilder(_store).Build(CaseWithSteps(1, 1), []);
        var b = new PromptBuilder(_store).Build(CaseWithSteps(4, 1), []);

        Assert.Equal(a.Messages[0].Text, b.Messages[0].Text); // system prompt
        Assert.Equal(a.Messages[1].Text, b.Messages[1].Text); // ticket
        Assert.Equal(PromptBuilder.SystemPrompt, a.Messages[0].Text);
    }

    /// <summary>The rule APIs enforce with a 400: each assistant tool call is followed by exactly one result with its ID.</summary>
    internal static void AssertEveryCallIsAnsweredOnce(IReadOnlyList<ChatMessage> messages)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            var calls = messages[i].Contents.OfType<FunctionCallContent>().Select(c => c.CallId).ToList();
            if (calls.Count == 0) continue;

            var results = messages.Skip(i + 1).TakeWhile(m => m.Role == ChatRole.Tool)
                .SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.CallId).ToList();
            Assert.Equal(calls, results);
        }

        var allResults = messages.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.CallId).ToList();
        Assert.Equal(allResults.Count, allResults.Distinct().Count());
    }

    private CaseFile CaseWithSteps(int steps, int callsPerStep, int resultChars = 100)
    {
        var cf = AgentLoopTests.NewCase();
        for (var s = 1; s <= steps; s++)
        {
            var calls = new List<StepCall>();
            for (var c = 0; c < callsPerStep; c++)
            {
                var id = $"call_{s}_{c}";
                var path = _store.WriteStepResult(cf.Id, s, c, new StoredResult(id, "get_timeline", "{}", new string('x', resultChars)));
                calls.Add(new StepCall(id, "get_timeline", "{}", $"get_timeline: step {s}", path));
            }

            cf.Steps.Add(new Step(s, calls, null));
        }

        return cf;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}

public sealed class OutboundGateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("emberops-gate-").FullName;

    [Fact]
    public async Task Auto_RedactsBeforeTheInnerClientSeesAnything_AndWritesAnAudit()
    {
        var inner = new ScriptedChatClient().Text("ok");
        var gate = Gate(inner, OutboundMode.Auto);

        await gate.GetResponseAsync([
            new ChatMessage(ChatRole.User, "Contact dana@northwind.example, conn Server=db;User Id=a;Password=Sup3rS3cret!"),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1", "card 4111 1111 1111 1111")]),
        ]);

        var seen = string.Join('\n', inner.Requests[0].Messages.SelectMany(m => m.Contents).Select(c => c switch
        {
            TextContent t => t.Text,
            FunctionResultContent r => r.Result?.ToString(),
            _ => "",
        }));
        Assert.DoesNotContain("Sup3rS3cret", seen);
        Assert.DoesNotContain("dana@", seen);
        Assert.Contains("[EMAIL:1]", seen);
        Assert.Contains("[PAN:****1111]", seen);

        var audit = JsonDocument.Parse(File.ReadAllText(gate.LastAuditPath!)).RootElement;
        Assert.True(audit.GetProperty("sent").GetBoolean());
        Assert.Equal(1_000, audit.GetProperty("usage").GetProperty("inputTokens").GetInt64());
        Assert.DoesNotContain("Sup3rS3cret", audit.GetRawText());
    }

    [Fact]
    public async Task Offline_NeverCallsTheInnerClient()
    {
        var inner = new ScriptedChatClient();
        var gate = Gate(inner, OutboundMode.Offline);
        OutboundRequest? prepared = null;
        gate.Prepared += r => prepared = r;

        var response = await gate.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]);

        Assert.Empty(inner.Requests);
        Assert.Contains("[dry-run]", response.Text);
        Assert.True(prepared!.EstimatedInputTokens > 0);
        Assert.False(JsonDocument.Parse(File.ReadAllText(gate.LastAuditPath!)).RootElement.GetProperty("sent").GetBoolean());
    }

    [Fact]
    public async Task Review_Denied_DoesNotSend()
    {
        var inner = new ScriptedChatClient().Text("ok");
        var gate = Gate(inner, OutboundMode.Review);
        gate.Review = (_, _) => Task.FromResult(false);

        await Assert.ThrowsAsync<OutboundDeniedException>(() => gate.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        Assert.Empty(inner.Requests);
    }

    [Fact]
    public async Task GateOutsideRecorder_RecordingContainsNoSecret()
    {
        var cassette = new ReplayStore(Path.Combine(_dir, "replay"));
        var gate = Gate(new RecordingChatClient(new ScriptedChatClient().Text("ok"), cassette), OutboundMode.Auto);

        await gate.GetResponseAsync([new ChatMessage(ChatRole.User, "token sk-proj-abcdefghijklmnop1234")]);

        var recording = File.ReadAllText(Directory.GetFiles(cassette.CassetteDirectory, "*.json").Single());
        Assert.DoesNotContain("sk-proj-abcdefghijklmnop1234", recording);
        Assert.Contains("[REDACTED:token]", recording);
    }

    [Fact]
    public async Task Registry_DeniedSourcePath_IsRefused()
    {
        var deny = new PathDenyList();
        var registry = new ToolRegistry(new Redactor(new PseudonymMap()), deny)
            .Add("read", "test", """{"type":"object"}""", (_, _, _) => Task.FromResult(
                new ToolResult("secret content", "read") { SourcePaths = ["src/Api/appsettings.Production.json"] }));

        var result = await registry.InvokeAsync(new FunctionCallContent("c1", "read", new Dictionary<string, object?>()),
            new ToolContext(AgentLoopTests.NewCase()), default);

        Assert.True(result.IsError);
        Assert.DoesNotContain("secret content", result.Content);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private OutboundGate Gate(IChatClient inner, OutboundMode mode) =>
        new(inner, new Redactor(new PseudonymMap()), new OutboundOptions { Mode = mode, AuditDirectory = Path.Combine(_dir, "outbound") }, new PricingOptions());
}
