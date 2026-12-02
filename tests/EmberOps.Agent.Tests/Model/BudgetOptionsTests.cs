using EmberOps.Agent.Budget;

namespace EmberOps.Agent.Tests.Model;

public sealed class BudgetOptionsTests
{
    private readonly BudgetOptions _options = new() { PerInvestigationUsd = 0.50m, MaxPerInvestigationUsd = 2.00m, GlobalUsd = 9m };

    [Theory]
    [InlineData(9, false, 2.00)]   // plenty left: the limit per investigation
    [InlineData(0.75, false, 0.75)] // little left: what's left
    [InlineData(-1, false, 0)]     // overspent: nothing
    [InlineData(0.75, true, 2.00)] // free runs ignore the global cap
    public void Ceiling_IsTheLowerOfTheLimitAndWhatsLeft(decimal left, bool free, decimal expected) =>
        Assert.Equal(expected, _options.Ceiling(left, free));

    [Fact]
    public void DefaultFor_IsLoweredToTheCeiling()
    {
        Assert.Equal(0.50m, _options.DefaultFor(9m, free: false));
        Assert.Equal(0.30m, _options.DefaultFor(0.30m, free: false));
    }

    [Theory]
    [InlineData(0.50, 9, false, null)]
    [InlineData(2.00, 9, false, null)]
    [InlineData(0, 9, false, "above $0.00")]
    [InlineData(2.01, 9, false, "$2.00 limit")]
    [InlineData(2.01, 9, true, "$2.00 limit")] // the limit applies to free runs too
    [InlineData(1.00, 0.50, false, "global cap")]
    [InlineData(1.00, 0.50, true, null)]
    public void Check_EnforcesTheLimitAndTheGlobalCap(decimal budget, decimal left, bool free, string? problem)
    {
        var result = _options.Check(budget, left, free);
        if (problem is null)
        {
            Assert.Null(result);
        }
        else
        {
            Assert.Contains(problem, result);
        }
    }
}
