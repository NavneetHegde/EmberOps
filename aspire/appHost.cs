#:package Aspire.Hosting.AppHost
#:package Aspire.Hosting.Dotnet
#:property PublishAot=false

// Package versions come from Directory.Packages.props (central package management).
// PublishAot=false: file-based apps default to native AOT, which pulls in the ILCompiler package
// (flagged NU1903). The app host is never published, so AOT only adds risk.
// Only runnable projects are resources here; the class libraries are built as their dependencies.

var builder = DistributedApplication.CreateBuilder(args);

// The Muse Ember key, stored in user secrets and shown masked in the dashboard.
// Aspire asks for it on first run. Each project receives it as MODEL_API_KEY, the name EmberClient reads.
var modelApiKey = builder.AddParameter("model-api-key", secret: true);

// Blazor Server UI.
builder.AddDotnetProject("web", "../src/EmberOps.Web/EmberOps.Web.csproj")
    .WithEnvironment("MODEL_API_KEY", modelApiKey);

// The CLI runs a single command and exits, so it doesn't start with the app.
// Start it from the dashboard to run `emberops ping` and read its output in the console logs.
builder.AddDotnetProject("cli", "../src/EmberOps.Cli/EmberOps.Cli.csproj")
    .WithArgs("ping")
    .WithEnvironment("MODEL_API_KEY", modelApiKey)
    .WithExplicitStart();

builder.Build().Run();
