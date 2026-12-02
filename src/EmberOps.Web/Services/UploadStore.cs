using System.Globalization;
using System.Text.RegularExpressions;
using EmberOps.Agent.Case;
using EmberOps.Logs.Parsing;
using Microsoft.AspNetCore.Components.Forms;

namespace EmberOps.Web.Services;

/// <summary>An uploaded file, with what the parsers think it is.</summary>
/// <param name="Format">The log parser that recognized it, or null.</param>
public sealed record UploadedFile(string Path, string Name, string? Format, int Lines);

/// <summary>Saves uploads to <c>.emberops/cases/&lt;id&gt;/uploads/</c>, before the case itself exists.</summary>
public sealed partial class UploadStore(CaseStore cases)
{
    /// <summary>Per file. <see cref="IBrowserFile.OpenReadStream"/> allows only 512 KB unless told otherwise.</summary>
    public const long MaxFileBytes = 200L * 1024 * 1024;

    /// <summary>The sample used for replays and demos, relative to the workspace root.</summary>
    public const string SampleLogs = "samples/PaymentsDemo/logs";

    private readonly ParserSelector _parsers = new();

    public string DirectoryFor(string caseId) => Path.Combine(cases.DirectoryFor(caseId), "uploads");

    public async Task<UploadedFile> SaveAsync(string caseId, IBrowserFile file, CancellationToken ct = default)
    {
        var path = PathFor(caseId, file.Name);
        await using (var source = file.OpenReadStream(MaxFileBytes, ct))
        await using (var target = File.Create(path))
        {
            await source.CopyToAsync(target, ct);
        }

        return Describe(path);
    }

    /// <summary>A ticket typed into the page, saved as Markdown so the ticket parser reads it like an uploaded one.</summary>
    public UploadedFile SaveTicketText(string caseId, string ticketId, string text)
    {
        var id = ticketId.Trim().TrimStart('#');
        var path = PathFor(caseId, $"ticket-{(id.Length == 0 ? "web" : id)}.md");
        File.WriteAllText(path, $"# Ticket #{id}\n\n{text.Trim()}\n");
        return Describe(path);
    }

    /// <summary>Copies the PaymentsDemo ticket and logs into the uploads. Null when the sample isn't there.</summary>
    public (UploadedFile Ticket, IReadOnlyList<UploadedFile> Logs)? CopySample(string caseId)
    {
        if (!Directory.Exists(SampleLogs))
        {
            return null;
        }

        var files = Directory.EnumerateFiles(SampleLogs).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var ticket = files.FirstOrDefault(f => Path.GetFileName(f).StartsWith("ticket", StringComparison.OrdinalIgnoreCase));
        if (ticket is null)
        {
            return null;
        }

        UploadedFile Copy(string source)
        {
            var target = PathFor(caseId, Path.GetFileName(source));
            File.Copy(source, target, overwrite: true);
            return Describe(target);
        }

        return (Copy(ticket), files.Where(f => f != ticket).Select(Copy).ToList());
    }

    /// <summary>Removes one upload. Only files inside the case's uploads folder.</summary>
    public void Delete(string caseId, string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(Path.GetFullPath(DirectoryFor(caseId)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(full);
        }
    }

    public UploadedFile Describe(string path)
    {
        var format = _parsers.SelectFor(path)?.Name;
        var lines = File.ReadLines(path).Count();
        return new UploadedFile(path, Path.GetFileName(path), format, lines);
    }

    public static string Summary(UploadedFile f)
    {
        var unit = f.Format is { } fmt && fmt.Contains("csv", StringComparison.OrdinalIgnoreCase) ? "rows" : "lines";
        return $"{f.Format ?? "not a recognized log format"} · {f.Lines.ToString("N0", CultureInfo.InvariantCulture)} {unit}";
    }

    private string PathFor(string caseId, string fileName)
    {
        var dir = DirectoryFor(caseId);
        Directory.CreateDirectory(dir);

        // The browser sends the name; never let it pick a folder.
        var safe = UnsafeChars().Replace(Path.GetFileName(fileName), "_");
        return Path.Combine(dir, safe.Length == 0 || safe.Trim('.').Length == 0 ? "upload.txt" : safe);
    }

    [GeneratedRegex(@"[^\w.\-]")]
    private static partial Regex UnsafeChars();
}
