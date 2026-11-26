using EmberOps.Agent.Model;
using EmberOps.Cli.Commands;
using EmberOps.Cli.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console.Cli;

// Configuration, lowest to highest priority:
//   1. defaults in the options classes (EmberOptions)
//   2. emberops.json in the current directory, if present
//   3. environment variables prefixed EMBEROPS_, e.g. EMBEROPS_Ember__Model=muse-ember-1.0
// The API key is never read from configuration; EmberClient reads the variable named by Ember:ApiKeyEnvVar.
var configuration = new ConfigurationBuilder()
    .SetBasePath(Directory.GetCurrentDirectory())
    .AddJsonFile("emberops.json", optional: true)
    .AddEnvironmentVariables("EMBEROPS_")
    .Build();

var services = new ServiceCollection();
services.AddSingleton<IConfiguration>(configuration);
services.Configure<EmberOptions>(configuration.GetSection(EmberOptions.SectionName));
services.AddSingleton<IChatClient, EmberClient>();

var app = new CommandApp(new TypeRegistrar(services));
app.Configure(config =>
{
    config.SetApplicationName("emberops");

    config.AddCommand<PingCommand>("ping")
        .WithDescription("Check that Muse Ember supports tool calling, reasoning effort and usage reporting.");

    config.AddCommand<IndexCommand>("index")
        .WithDescription("Index a C# repository into .emberops/index.db (local, no model calls).")
        .WithExample("index", "samples/PaymentsDemo");

    config.AddCommand<SearchCommand>("search")
        .WithDescription("Search the code index by keyword, name or string literal.")
        .WithExample("search", "\"transaction lookup\"");

    config.AddCommand<TimelineCommand>("timeline")
        .WithDescription("Correlate a ticket with its logs into timelines, each event mapped to code (local, no model calls).")
        .WithExample("timeline", "--ticket", "samples/PaymentsDemo/logs/ticket-12345.md", "--logs", "samples/PaymentsDemo/logs", "--repo", "samples/PaymentsDemo");

    config.AddCommand<InvestigateCommand>("investigate")
        .WithDescription("Run the agent loop on a ticket and its logs. --dry-run prints each request instead of sending it.")
        .WithExample("investigate", "--ticket", "samples/PaymentsDemo/logs/ticket-12345.md", "--logs", "samples/PaymentsDemo/logs", "--repo", "samples/PaymentsDemo", "--dry-run");
});

// First Ctrl+C cancels the running command, so it can stop cleanly between requests.
// A second Ctrl+C ends the process at once, in case a command doesn't respond to cancellation.
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cts.IsCancellationRequested)
    {
        return; // e.Cancel stays false: the runtime terminates the process.
    }

    e.Cancel = true;
    cts.Cancel();
};

return await app.RunAsync(args, cts.Token);
