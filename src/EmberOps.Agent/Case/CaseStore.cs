using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using EmberOps.Redaction;

namespace EmberOps.Agent.Case;

/// <summary>
/// Case files on disk: <c>.emberops/cases/&lt;id&gt;/</c> holds <c>case.json</c>, <c>pseudonyms.json</c>,
/// one <c>steps/NNN.json</c> per tool result, and the uploaded evidence.
/// </summary>
public sealed class CaseStore(string root = CaseStore.DefaultRoot)
{
    public const string DefaultRoot = ".emberops/cases";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Root { get; } = Path.GetFullPath(root);

    /// <summary>A new case ID: sortable by time, unique enough for one developer's machine.</summary>
    public static string NewId() =>
        DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];

    public string DirectoryFor(string caseId) => Path.Combine(Root, caseId);

    public string PseudonymPath(string caseId) => Path.Combine(DirectoryFor(caseId), "pseudonyms.json");

    /// <summary>Writes <c>case.json</c> atomically, so a crash mid-write never leaves half a file.</summary>
    public void Save(CaseFile cf, PseudonymMap? map = null)
    {
        var dir = DirectoryFor(cf.Id);
        Directory.CreateDirectory(dir);
        WriteAtomically(Path.Combine(dir, "case.json"), JsonSerializer.Serialize(cf, Json));
        map?.Save(PseudonymPath(cf.Id));
    }

    public CaseFile Load(string caseId) =>
        JsonSerializer.Deserialize<CaseFile>(File.ReadAllText(Path.Combine(DirectoryFor(caseId), "case.json")), Json)
        ?? throw new InvalidDataException($"Case {caseId} is empty.");

    /// <summary>
    /// Stores one tool result in full and returns its path relative to the case directory:
    /// <c>steps/007.json</c>, or <c>steps/007-2.json</c> for the second call in the same step.
    /// </summary>
    public string WriteStepResult(string caseId, int step, int callIndex, StoredResult result)
    {
        var relative = $"steps/{step:D3}{(callIndex == 0 ? "" : "-" + (callIndex + 1))}.json";
        var path = Path.Combine(DirectoryFor(caseId), relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteAtomically(path, JsonSerializer.Serialize(result, Json));
        return relative;
    }

    public StoredResult ReadStepResult(string caseId, string relativePath) =>
        JsonSerializer.Deserialize<StoredResult>(File.ReadAllText(Path.Combine(DirectoryFor(caseId), relativePath)), Json)
        ?? throw new InvalidDataException($"Step result {relativePath} is empty.");

    private static void WriteAtomically(string path, string content)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, content);
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>A full tool result as stored on disk. <see cref="Content"/> is already redacted.</summary>
public sealed record StoredResult(string CallId, string Tool, string ArgumentsJson, string Content);
