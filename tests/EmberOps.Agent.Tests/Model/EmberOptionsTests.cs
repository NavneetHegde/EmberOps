using EmberOps.Agent.Budget;
using EmberOps.Agent.Model;

namespace EmberOps.Agent.Tests.Model;

public sealed class EmberOptionsTests
{
    [Fact]
    public void Choices_WithNoModelsListed_IsJustTheDefault()
    {
        var options = new EmberOptions();
        Assert.Equal([options.Model], options.Choices().Select(c => c.Id));
    }

    [Fact]
    public void Choices_PutsTheDefaultFirst_WhenTheListLeavesItOut()
    {
        var options = new EmberOptions { Models = [new ModelChoice { Id = "muse-other" }] };
        Assert.Equal([options.Model, "muse-other"], options.Choices().Select(c => c.Id));
    }

    [Fact]
    public void Find_IsCaseInsensitive_AndRejectsUnlistedModels()
    {
        var options = new EmberOptions { Models = [new ModelChoice { Id = "muse-other" }] };
        Assert.NotNull(options.Find("MUSE-OTHER"));
        Assert.NotNull(options.Find(null)); // the default
        Assert.Null(options.Find("gpt-something"));
    }

    [Fact]
    public void PricingFor_UsesTheModelsOwnRates_ElseTheFallback()
    {
        var own = new PricingOptions { InputPerMillion = 1m };
        var fallback = new PricingOptions();
        var options = new EmberOptions { Models = [new ModelChoice { Id = "priced", Pricing = own }, new ModelChoice { Id = "unpriced" }] };

        Assert.Same(own, options.PricingFor("priced", fallback));
        Assert.Same(fallback, options.PricingFor("unpriced", fallback));
        Assert.Same(fallback, options.PricingFor(null, fallback));
    }
}
