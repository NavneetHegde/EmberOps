using System.Text;
using System.Text.RegularExpressions;

namespace EmberOps.Execution;

/// <summary>One file's change: the lines it had and the lines it gets.</summary>
public sealed record FileEdit(string Path, string Before, string After);

/// <summary>Why a patch couldn't be applied. Nothing has been written when this is thrown.</summary>
public sealed class PatchException(string message) : Exception(message);

/// <summary>
/// Applies the <c>proposed_patch</c> from a report. Model-written diffs are often rough: hunk headers without line
/// numbers (<c>@@</c>), no file headers, lost indentation, a trailing comment. So hunks are placed by matching their
/// context and removed lines against the file (whitespace-insensitive), never by line numbers, and re-indented to
/// the file. Every hunk must match exactly one place, or nothing is changed.
/// </summary>
public static partial class PatchApplier
{
    /// <summary>
    /// The edits the patch makes, computed without writing anything.
    /// </summary>
    /// <param name="repoRoot">Paths in the patch are relative to this folder.</param>
    /// <param name="fallbackPath">The file to patch when the diff has no <c>---</c>/<c>+++</c> header (the report's only file to change).</param>
    /// <exception cref="PatchException">The text isn't a diff, names no file, or a hunk doesn't match exactly once.</exception>
    public static IReadOnlyList<FileEdit> Plan(string patch, string repoRoot, string? fallbackPath = null)
    {
        var files = Parse(Normalize(patch), fallbackPath);
        var root = Path.GetFullPath(repoRoot);
        var edits = new List<FileEdit>();
        foreach (var (path, hunks) in files)
        {
            var full = Path.GetFullPath(Path.Combine(root, path));
            if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new PatchException($"{path} is outside the repository.");
            }

            if (!File.Exists(full))
            {
                throw new PatchException($"{path} doesn't exist in the repository.");
            }

            var before = File.ReadAllText(full);
            var newline = before.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var lines = before.ReplaceLineEndings("\n").Split('\n').ToList();
            foreach (var hunk in hunks)
            {
                ApplyHunk(lines, hunk, path);
            }

            edits.Add(new FileEdit(path, before, string.Join(newline, lines)));
        }

        return edits;
    }

    /// <summary>Writes the planned edits.</summary>
    public static void Write(IEnumerable<FileEdit> edits, string repoRoot, bool reverse = false)
    {
        foreach (var e in edits)
        {
            File.WriteAllText(Path.Combine(repoRoot, e.Path), reverse ? e.Before : e.After);
        }
    }

    private sealed record Hunk(List<(char Op, string Text)> Lines);

    /// <summary>
    /// Unescapes a patch that arrived as one line with literal <c>\n</c>s (seen in real runs), and drops a
    /// surrounding Markdown fence.
    /// </summary>
    private static string Normalize(string patch)
    {
        var text = patch.ReplaceLineEndings("\n");
        if (!text.Contains('\n') && text.Contains("\\n", StringComparison.Ordinal))
        {
            text = text.Replace("\\n", "\n", StringComparison.Ordinal).Replace("\\\"", "\"", StringComparison.Ordinal);
        }

        var lines = text.Split('\n').ToList();
        if (lines.Count > 0 && lines[0].TrimStart().StartsWith("```", StringComparison.Ordinal)) lines.RemoveAt(0);
        if (lines.Count > 0 && lines[^1].TrimStart().StartsWith("```", StringComparison.Ordinal)) lines.RemoveAt(lines.Count - 1);
        return string.Join('\n', lines);
    }

    private static List<(string Path, List<Hunk> Hunks)> Parse(string patch, string? fallbackPath)
    {
        var files = new List<(string Path, List<Hunk> Hunks)>();
        List<Hunk>? hunks = null;
        Hunk? hunk = null;

        foreach (var raw in patch.Split('\n'))
        {
            if (raw.StartsWith("diff --git ", StringComparison.Ordinal) || raw.StartsWith("index ", StringComparison.Ordinal))
            {
                continue;
            }

            // "--- a/x" starts a file; "+++ b/x" names it (or starts it, when the --- line is missing).
            if (raw.StartsWith("--- ", StringComparison.Ordinal) || raw.StartsWith("+++ ", StringComparison.Ordinal))
            {
                if (HeaderPath(raw[4..]) is { } path)
                {
                    if (raw[0] == '+' && hunks is { Count: 0 } && files.Count > 0)
                    {
                        files[^1] = (path, hunks);
                    }
                    else
                    {
                        hunks = [];
                        files.Add((path, hunks));
                    }
                }

                hunk = null;
                continue;
            }

            if (raw.StartsWith("@@", StringComparison.Ordinal))
            {
                hunk = null; // the next diff line starts a new hunk
                continue;
            }

            if (raw.Length == 0 || raw.StartsWith('\\'))
            {
                if (hunk is not null && raw.Length == 0)
                {
                    hunk.Lines.Add((' ', "")); // a blank context line whose leading space was trimmed
                }

                continue;
            }

            var op = raw[0];
            if (op is not ('+' or '-' or ' '))
            {
                // Prose or a comment after the diff ("# keeps the existing test green"): not part of it.
                hunk = null;
                continue;
            }

            if (hunks is null)
            {
                if (fallbackPath is null)
                {
                    throw new PatchException("The patch doesn't name a file (no --- a/path header). Pass the file to patch.");
                }

                hunks = [];
                files.Add((fallbackPath.Replace('\\', '/'), hunks));
            }

            if (hunk is null)
            {
                hunk = new Hunk([]);
                hunks.Add(hunk);
            }

            hunk.Lines.Add((op, raw[1..]));
        }

        // Trailing blank context lines carry no information and only make matching harder.
        foreach (var (_, list) in files)
        {
            foreach (var h in list)
            {
                while (h.Lines.Count > 0 && h.Lines[^1] is (' ', var t) && t.Trim().Length == 0)
                {
                    h.Lines.RemoveAt(h.Lines.Count - 1);
                }
            }

            list.RemoveAll(h => !h.Lines.Any(l => l.Op != ' '));
        }

        files.RemoveAll(f => f.Hunks.Count == 0);
        return files.Count == 0
            ? throw new PatchException("The patch has no changes: it isn't a unified diff (lines starting with - and +).")
            : files;
    }

    private static string? HeaderPath(string header)
    {
        var path = header.Split('\t')[0].Trim();
        if (path == "/dev/null" || path.Length == 0)
        {
            return null;
        }

        return (path.StartsWith("a/", StringComparison.Ordinal) || path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path)
            .Replace('\\', '/');
    }

    private static void ApplyHunk(List<string> lines, Hunk hunk, string path)
    {
        var old = hunk.Lines.Where(l => l.Op != '+').ToList();
        if (old.Count == 0)
        {
            throw new PatchException($"A hunk for {path} only adds lines and has no context to place it by.");
        }

        var matches = new List<int>();
        for (var i = 0; i + old.Count <= lines.Count; i++)
        {
            if (old.Select((l, k) => Same(l.Text, lines[i + k])).All(x => x))
            {
                matches.Add(i);
            }
        }

        if (matches.Count != 1)
        {
            var first = old.First(l => l.Text.Trim().Length > 0).Text.Trim();
            throw new PatchException(matches.Count == 0
                ? $"A hunk doesn't match {path}: no place has \"{first}\" followed by the rest of its lines. Was the file already patched?"
                : $"A hunk matches {path} in {matches.Count} places. Add context lines so it matches one.");
        }

        // Model diffs sometimes lose indentation. Shift added lines by the gap between the file's indentation and
        // the patch's, measured on the first non-blank line the hunk matched.
        var at = matches[0];
        var anchor = old.Select((l, k) => (l, k)).First(x => x.l.Text.Trim().Length > 0);
        var shift = Indent(lines[at + anchor.k]) - Indent(anchor.l.Text);

        var result = new List<string>();
        var fileIndex = at;
        foreach (var (op, text) in hunk.Lines)
        {
            switch (op)
            {
                case ' ':
                    result.Add(lines[fileIndex++]); // keep the file's own text for context lines
                    break;
                case '-':
                    fileIndex++;
                    break;
                default:
                    result.Add(Reindent(text, shift));
                    break;
            }
        }

        lines.RemoveRange(at, old.Count);
        lines.InsertRange(at, result);
    }

    private static bool Same(string a, string b) => Squash().Replace(a.Trim(), " ") == Squash().Replace(b.Trim(), " ");

    private static int Indent(string line) => line.Length - line.TrimStart(' ', '\t').Length;

    private static string Reindent(string text, int shift) =>
        shift > 0 && text.Trim().Length > 0 ? new string(' ', shift) + text
        : shift < 0 && text.Trim().Length > 0 ? text[Math.Min(-shift, Indent(text))..]
        : text;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Squash();
}
