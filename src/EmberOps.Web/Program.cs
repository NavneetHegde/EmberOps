using EmberOps.Agent;
using EmberOps.Agent.Case;
using EmberOps.Web.Components;
using EmberOps.Web.Services;

var builder = WebApplication.CreateBuilder(args);

// The CLI keeps its state in .emberops/ under the directory it runs in, and every path in EmberOps.Agent is relative
// to that. The Web app may be started from its project folder (Aspire, an IDE) or the repo root (dotnet run), so it
// finds the workspace first and works from there: both front ends then share one index, one case folder, one ledger.
var workspace = Workspace.Find(builder.Configuration["EmberOps:Workspace"], builder.Environment.ContentRootPath);
Directory.SetCurrentDirectory(workspace);

// Same configuration sources as the CLI, on top of appsettings.json.
builder.Configuration
    .AddJsonFile(Path.Combine(workspace, "emberops.json"), optional: true)
    .AddEnvironmentVariables("EMBEROPS_");

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddEmberOps(builder.Configuration); // shared with the CLI
builder.Services.AddSingleton<InvestigationHost>();
builder.Services.AddSingleton<IndexingService>();
builder.Services.AddSingleton<UploadStore>();
builder.Services.AddSingleton<ReportLoader>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Downloads for the Report page's export buttons. The ID must name an existing case folder.
app.MapGet("/runs/{id}/report.md", (string id, ReportLoader reports) =>
    Workspace.CaseFile(reports.MarkdownPath(id)) is { } path
        ? Results.File(path, "text/markdown; charset=utf-8", $"emberops-report-{id}.md")
        : Results.NotFound());

// The self-contained HTML report, opened in a new tab. It has no scripts, and the sandbox CSP keeps it that way.
app.MapGet("/runs/{id}/report.html", (string id, ReportLoader reports, HttpContext http) =>
{
    if (reports.Html(id) is not { } html)
    {
        return Results.NotFound();
    }

    http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
    return Results.Content(html, "text/html; charset=utf-8");
});

app.MapGet("/runs/{id}/case.json", (string id, CaseStore cases) =>
    Workspace.CaseFile(Path.Combine(cases.DirectoryFor(id), "case.json")) is { } path
        ? Results.File(path, "application/json", $"emberops-case-{id}.json")
        : Results.NotFound());

app.Logger.LogInformation("EmberOps workspace: {Workspace}", workspace);
app.Run();

internal static class Workspace
{
    /// <summary>The configured folder, else the nearest folder up from the content root that has <c>.emberops/</c> or <c>EmberOps.slnx</c>.</summary>
    public static string Find(string? configured, string contentRoot)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured, contentRoot);
        }

        for (var dir = new DirectoryInfo(contentRoot); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".emberops")) || File.Exists(Path.Combine(dir.FullName, "EmberOps.slnx")))
            {
                return dir.FullName;
            }
        }

        return Directory.GetCurrentDirectory();
    }

    /// <summary>The path if it exists and lies under the cases root (the ID came from a URL).</summary>
    public static string? CaseFile(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetFullPath(CaseStore.DefaultRoot) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
    }
}
