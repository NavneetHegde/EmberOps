using EmberOps.Agent.Budget;
using EmberOps.Agent.Case;
using EmberOps.Agent.Model;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EmberOps.Agent;

/// <summary>The service registration shared by the CLI and the Web app, so both front ends run the same agent.</summary>
public static class EmberOpsServiceCollectionExtensions
{
    /// <summary>
    /// Binds the <c>Ember</c>, <c>Pricing</c>, <c>Budget</c> and <c>Outbound</c> sections and registers the Muse Ember
    /// client and the case store. Indexing isn't registered: the CLI runs it directly and the Web app through its own <c>IndexingService</c>.
    /// </summary>
    /// <remarks>
    /// The options are shared singletons. A caller that needs a different value for one run (the outbound mode, say)
    /// copies the options first, so one investigation never changes another's settings.
    /// </remarks>
    public static IServiceCollection AddEmberOps(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<EmberOptions>(configuration.GetSection(EmberOptions.SectionName));
        services.Configure<PricingOptions>(configuration.GetSection(PricingOptions.SectionName));
        services.Configure<BudgetOptions>(configuration.GetSection(BudgetOptions.SectionName));
        services.Configure<OutboundOptions>(configuration.GetSection(OutboundOptions.SectionName));

        services.TryAddSingleton<IChatClient, EmberClient>();
        services.TryAddSingleton(_ => new CaseStore());
        return services;
    }

    /// <summary>A copy of <paramref name="options"/> with another mode, for one run.</summary>
    public static OutboundOptions WithMode(this OutboundOptions options, OutboundMode mode) => new()
    {
        Mode = mode,
        AuditDirectory = options.AuditDirectory,
        DenyGlobs = [.. options.DenyGlobs],
    };
}
