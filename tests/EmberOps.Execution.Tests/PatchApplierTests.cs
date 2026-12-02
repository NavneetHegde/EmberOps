using EmberOps.Execution;

namespace EmberOps.Execution.Tests;

/// <summary>The patch shapes real <c>finish_investigation</c> calls produced on PaymentsDemo (Dec 1 tuning runs).</summary>
public sealed class PatchApplierTests : IDisposable
{
    private const string Lookup = """
        public sealed class TransactionLookup
        {
            public Task<Transaction?> FindAsync(string orderId, string transCookie)
            {
                var match = store.All
                    .Where(t => t.OrderId == orderId && t.Status == Status.Approved)
                    .OrderByDescending(t => t.CreatedAt)
                    .FirstOrDefault();
                return Task.FromResult(match);
            }
        }
        """;

    private const string Fixed = ".Where(t => t.OrderId == orderId && t.TransCookie == transCookie && t.Status == Status.Approved)";

    private readonly string _root = Directory.CreateTempSubdirectory("emberops-patch-").FullName;

    public PatchApplierTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllText(Path.Combine(_root, "src", "TransactionLookup.cs"), Lookup.ReplaceLineEndings("\r\n"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ProperUnifiedDiff_IsApplied_AndKeepsLineEndings()
    {
        var patch = """
            --- a/src/TransactionLookup.cs
            +++ b/src/TransactionLookup.cs
            @@ -5,4 +5,4 @@
                     var match = store.All
            -            .Where(t => t.OrderId == orderId && t.Status == Status.Approved)
            +            .Where(t => t.OrderId == orderId && t.TransCookie == transCookie && t.Status == Status.Approved)
                         .OrderByDescending(t => t.CreatedAt)
            """;

        var edit = Assert.Single(PatchApplier.Plan(patch, _root));

        Assert.Equal("src/TransactionLookup.cs", edit.Path);
        Assert.Contains("            " + Fixed + "\r\n", edit.After);
        Assert.DoesNotContain("orderId && t.Status", edit.After);
    }

    [Fact]
    public void NoHeaders_UsesTheFallbackFile()
    {
        var patch = """
            -            .Where(t => t.OrderId == orderId && t.Status == Status.Approved)
            +            .Where(t => t.OrderId == orderId && t.TransCookie == transCookie && t.Status == Status.Approved)
            """;

        Assert.Throws<PatchException>(() => PatchApplier.Plan(patch, _root));
        var edit = Assert.Single(PatchApplier.Plan(patch, _root, fallbackPath: "src/TransactionLookup.cs"));
        Assert.Contains(Fixed, edit.After);
    }

    [Fact]
    public void LostIndentation_AndTrailingComment_AreHandled()
    {
        var patch = """
            --- src/TransactionLookup.cs
            - .Where(t => t.OrderId == orderId && t.Status == Status.Approved)
            + .Where(t => t.OrderId == orderId && t.TransCookie == transCookie && t.Status == Status.Approved)
            # Keeps the already-approved test green.
            """;

        var edit = Assert.Single(PatchApplier.Plan(patch, _root));
        Assert.Contains("\r\n            " + Fixed + "\r\n", edit.After);
    }

    [Fact]
    public void BareHunkHeader_AndEscapedNewlines_AreHandled()
    {
        const string patch = @"--- a/src/TransactionLookup.cs\n+++ b/src/TransactionLookup.cs\n@@\n-            .Where(t => t.OrderId == orderId && t.Status == Status.Approved)\n+            .Where(t => t.OrderId == orderId && t.TransCookie == transCookie && t.Status == Status.Approved)";

        Assert.Contains(Fixed, Assert.Single(PatchApplier.Plan(patch, _root)).After);
    }

    [Fact]
    public void AlreadyApplied_OrProse_IsRefusedWithoutWriting()
    {
        var path = Path.Combine(_root, "src", "TransactionLookup.cs");
        var before = File.ReadAllText(path);

        Assert.Throws<PatchException>(() => PatchApplier.Plan("Add transCookie to the Where clause in FindAsync.", _root, "src/TransactionLookup.cs"));
        Assert.Throws<PatchException>(() => PatchApplier.Plan("--- a/src/TransactionLookup.cs\n-    var nothing = here;\n+    var x = 1;", _root));
        Assert.Throws<PatchException>(() => PatchApplier.Plan("--- a/../outside.cs\n-a\n+b", _root));
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public void Write_ThenReverse_RestoresTheFile()
    {
        var path = Path.Combine(_root, "src", "TransactionLookup.cs");
        var before = File.ReadAllText(path);
        var edits = PatchApplier.Plan("--- a/src/TransactionLookup.cs\n-.Where(t => t.OrderId == orderId && t.Status == Status.Approved)\n+" + Fixed, _root);

        PatchApplier.Write(edits, _root);
        Assert.Contains(Fixed, File.ReadAllText(path));

        PatchApplier.Write(edits, _root, reverse: true);
        Assert.Equal(before, File.ReadAllText(path));
    }
}
