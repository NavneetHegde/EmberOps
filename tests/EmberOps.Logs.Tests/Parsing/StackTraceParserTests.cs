using EmberOps.Logs.Parsing;

namespace EmberOps.Logs.Tests.Parsing;

public sealed class StackTraceParserTests
{
    [Theory]
    [InlineData("Payments.RefundProcessor.<ProcessAsync>d__4.MoveNext", "Payments.RefundProcessor.ProcessAsync")]
    [InlineData("Payments.Caching.MerchantCache.<>c__DisplayClass6_0.<RefreshAsync>b__0", "Payments.Caching.MerchantCache.RefreshAsync")]
    [InlineData("Payments.RefundProcessor.<ProcessAsync>g__Local|3_0", "Payments.RefundProcessor.ProcessAsync")]
    [InlineData("Payments.Outer+Inner.Run", "Payments.Outer.Inner.Run")]
    [InlineData("System.Linq.Enumerable.WhereSelectListIterator`2.MoveNext", "System.Linq.Enumerable.WhereSelectListIterator.MoveNext")]
    [InlineData("Microsoft.AspNetCore.Http.RequestDelegateFactory.ExecuteTaskResult[T]", "Microsoft.AspNetCore.Http.RequestDelegateFactory.ExecuteTaskResult")]
    [InlineData("Payments.RetryPolicy.ExecuteAsync", "Payments.RetryPolicy.ExecuteAsync")]
    [InlineData("Payments.RetryPolicy..ctor", "Payments.RetryPolicy..ctor")]
    public void NormalizeMethod_UndoesCompilerGeneratedNames(string printed, string expected) =>
        Assert.Equal(expected, StackTraceParser.NormalizeMethod(printed));

    [Fact]
    public void ParseFrame_ReadsFileAndLine()
    {
        var frame = StackTraceParser.ParseFrame(
            @"   at Payments.RetryPolicy.ExecuteAsync(Func`1 operation, CancellationToken ct) in C:\src\PaymentsDemo\src\Payments\RetryPolicy.cs:line 19");

        Assert.NotNull(frame);
        Assert.Equal("Payments.RetryPolicy.ExecuteAsync", frame.Method);
        Assert.Equal(@"C:\src\PaymentsDemo\src\Payments\RetryPolicy.cs", frame.File);
        Assert.Equal(19, frame.Line);
    }

    [Fact]
    public void ParseFrame_WithoutSourceInfo_HasNoFileOrLine()
    {
        var frame = StackTraceParser.ParseFrame("   at System.Linq.Enumerable.WhereSelectListIterator`2.MoveNext()");

        Assert.NotNull(frame);
        Assert.Null(frame.File);
        Assert.Null(frame.Line);
    }

    [Fact]
    public void Parse_InnerException_KeepsOuterTypeAndAllFrames()
    {
        var ex = StackTraceParser.Parse("""
            System.Net.Http.HttpRequestException: Connection refused (connector.sandbox.local:443)
             ---> System.Net.Sockets.SocketException (10061): Connection refused
               at System.Net.Sockets.Socket.AwaitableSocketAsyncEventArgs.ThrowException(SocketError error, CancellationToken cancellationToken)
               --- End of inner exception stack trace ---
               at Payments.RetryPolicy.<ExecuteAsync>d__2.MoveNext() in C:\src\RetryPolicy.cs:line 19
            --- End of stack trace from previous location ---
               at Payments.RefundProcessor.<ProcessAsync>d__4.MoveNext() in C:\src\RefundProcessor.cs:line 44
            """);

        Assert.NotNull(ex);
        Assert.Equal("System.Net.Http.HttpRequestException", ex.Type);
        Assert.Equal("Connection refused (connector.sandbox.local:443)", ex.Message);
        Assert.Equal(
            ["System.Net.Sockets.Socket.AwaitableSocketAsyncEventArgs.ThrowException", "Payments.RetryPolicy.ExecuteAsync", "Payments.RefundProcessor.ProcessAsync"],
            ex.Frames.Select(f => f.Method));
    }

    [Fact]
    public void Parse_PlainText_ReturnsNull() =>
        Assert.Null(StackTraceParser.Parse(["a second line of a long message"]));
}
