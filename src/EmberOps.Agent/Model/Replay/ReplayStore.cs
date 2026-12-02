using System.Text.Encodings.Web;
using System.Text.Json;

namespace EmberOps.Agent.Model.Replay;

/// <summary>
/// Reads and writes recordings for one <b>cassette</b>: a named folder of recordings under
/// <c>.emberops/replay/</c>. Separate cassettes keep the Day 7 <c>demo</c> run safe from day-to-day re-recording.
/// </summary>
public sealed class ReplayStore
{
    public const string DefaultRoot = ".emberops/replay";
    public const string DefaultCassette = "default";

    // Relaxed escaping keeps quotes in tool arguments readable: \"word\" instead of \u0022word\u0022.
    // The default escaping protects JSON embedded in HTML; these files are only ever read by people and by this class.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public ReplayStore(string cassetteDirectory)
    {
        CassetteDirectory = Path.GetFullPath(cassetteDirectory);
    }

    /// <summary>A store for <c>.emberops/replay/&lt;cassette&gt;</c> under <paramref name="workingDirectory"/>.</summary>
    public static ReplayStore ForCassette(string workingDirectory, string cassette = DefaultCassette) =>
        new(Path.Combine(workingDirectory, DefaultRoot, cassette));

    public string CassetteDirectory { get; }

    /// <summary>A file with this name in a cassette folder protects it from <c>--record</c>: the <c>demo</c> run, say.</summary>
    public const string LockFileName = ".locked";

    /// <summary>True when the cassette has a <see cref="LockFileName"/> file and must not be recorded over.</summary>
    public bool IsLocked => File.Exists(Path.Combine(CassetteDirectory, LockFileName));

    /// <summary>Protects the cassette from being recorded over. Replaying it still works.</summary>
    public void Lock(string? note = null)
    {
        Directory.CreateDirectory(CassetteDirectory);
        File.WriteAllText(Path.Combine(CassetteDirectory, LockFileName), note ?? "Locked: delete this file to record over the cassette.");
    }

    /// <summary>Misses are written here, so they never count as recordings.</summary>
    public string MissDirectory => Path.Combine(CassetteDirectory, "misses");

    internal string PathFor(string hash) => Path.Combine(CassetteDirectory, hash + ".json");

    internal ReplayEntry? TryRead(string hash)
    {
        var path = PathFor(hash);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<ReplayEntry>(File.ReadAllText(path), Json)
            : null;
    }

    internal void Write(ReplayEntry entry) => WriteAtomically(PathFor(entry.Hash), entry);

    internal string WriteMiss(string hash, object request)
    {
        var path = Path.Combine(MissDirectory, hash + ".json");
        WriteAtomically(path, request);
        return path;
    }

    /// <summary>
    /// Write to a temp file, then rename. A crash mid-write leaves the old file or none, never half a JSON file
    /// that would break every later replay.
    /// </summary>
    private static void WriteAtomically<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
        File.Move(temp, path, overwrite: true);
    }
}
