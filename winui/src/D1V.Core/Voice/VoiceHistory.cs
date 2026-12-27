namespace D1V.Core.Voice;

/// <summary>
/// What voice control heard and did, one line per event, kept on this PC only. No sound is
/// stored, only the words; the oldest lines are dropped past <see cref="Limit"/>.
/// </summary>
public sealed class VoiceHistory(string file, int limit = 500)
{
    private readonly object _gate = new();

    public string File { get; } = file;
    public int Limit { get; } = limit;

    /// <summary>One line: time, source, kind, then the fields.</summary>
    public static string Line(DateTimeOffset at, string source, string kind, params string[] fields) =>
        string.Join('\t', new[] { at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), source, kind }.Concat(fields)
            .Select(text => text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ')));

    public void Add(string line)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(File))!);
                var lines = System.IO.File.Exists(File) ? System.IO.File.ReadAllLines(File).Where(l => l.Length > 0).ToList() : [];
                lines.Add(line);
                if (lines.Count > Limit) lines.RemoveRange(0, lines.Count - Limit);
                System.IO.File.WriteAllLines(File, lines);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // History is a convenience: a locked file loses a line, nothing else.
            }
        }
    }
}
