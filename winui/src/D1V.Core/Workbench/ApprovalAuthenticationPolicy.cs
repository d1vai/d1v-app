using D1V.Core.Protocol;

namespace D1V.Core.Workbench;

/// <summary>
/// When an answer to an approval must first be confirmed with Windows Hello
/// (ApprovalAuthenticationPolicy.swift). With the setting on, two answers need it: "Always Allow"
/// (it grants a lasting permission), and allowing an approval that is dangerous: flagged
/// <c>local_only</c> by the daemon, or naming a path outside the session's project.
/// </summary>
public static class ApprovalAuthenticationPolicy
{
    /// <summary>Tools whose subject is a list of paths, one per line (spaces belong to the path).</summary>
    private static readonly HashSet<string> FileEditTools = new(StringComparer.OrdinalIgnoreCase) { "edit", "write", "apply_patch" };

    /// <summary>Paths commands touch all the time, not "outside the project" in any sense that matters.</summary>
    private static readonly HashSet<string> HarmlessPaths = new(StringComparer.OrdinalIgnoreCase)
        { "/dev/null", "/dev/stdout", "/dev/stderr", "/dev/stdin", "/dev/tty" };

    private static readonly string[] HomeVariables = ["%USERPROFILE%", "$env:USERPROFILE", "${HOME}", "$HOME"];

    public static bool RequiresAuthentication(LocalDecision decision, LocalApproval approval, LocalSessionInfo? session, bool enabled, string homeDirectory)
    {
        if (!enabled || !decision.Allows()) return false;
        return decision == LocalDecision.AllowAlways || IsDangerous(approval, session, homeDirectory);
    }

    /// <summary>
    /// Flagged by the daemon, or naming a path outside the project. A session that is not known
    /// counts as dangerous: with nothing to compare with, the safe answer is to ask.
    /// </summary>
    public static bool IsDangerous(LocalApproval approval, LocalSessionInfo? session, string homeDirectory)
    {
        if (approval.LocalOnly || session is null) return true;
        return OutsidePaths(approval.Subject, session.Cwd, session.ProjectRoot ?? session.Cwd, homeDirectory,
            wholeLines: FileEditTools.Contains(approval.Tool)).Count > 0;
    }

    /// <summary>
    /// Absolute, home and <c>..</c> paths in a path or command line that resolve outside
    /// <paramref name="projectRoot"/> (nor inside <paramref name="cwd"/>, which may be a worktree elsewhere).
    /// </summary>
    public static IReadOnlyList<string> OutsidePaths(string subject, string cwd, string projectRoot, string homeDirectory, bool wholeLines = false)
    {
        var outside = new List<string>();
        foreach (var token in wholeLines ? subject.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Tokens(subject))
        {
            if (!wholeLines && !LooksLikePath(token)) continue;
            var resolved = Resolve(token, cwd, homeDirectory);
            if (HarmlessPaths.Contains(resolved)) continue;
            if (IsInside(resolved, projectRoot) || IsInside(resolved, cwd)) continue;
            outside.Add(resolved);
        }
        return outside;
    }

    /// <summary>The words of a command line; a quoted string stays one word, spaces and all.</summary>
    private static IEnumerable<string> Tokens(string subject)
    {
        var word = new System.Text.StringBuilder();
        var quote = '\0';
        foreach (var c in subject)
        {
            if (quote != '\0' && c != quote && c is not ('\r' or '\n')) { word.Append(c); continue; }
            if (quote == '\0' && !(char.IsWhiteSpace(c) || c is '"' or '\'' or '`' or ';' or '|' or '&' or '<' or '>' or '(' or ')' or '=' or ','))
            {
                word.Append(c);
                continue;
            }
            if (word.Length > 0) { yield return Trimmed(word.ToString()); word.Clear(); }
            quote = quote == '\0' && c is '"' or '\'' ? c : '\0';
        }
        if (word.Length > 0) yield return Trimmed(word.ToString());
    }

    /// <summary>Drops what a redirect (<c>2&gt;</c>) or a <c>-Path:</c> switch leaves in front of a path.</summary>
    private static string Trimmed(string token)
    {
        if (token.StartsWith('-') && token.IndexOf(':') is var colon and > 1) token = token[(colon + 1)..];
        // Leading digits belong to a redirect; a drive ("C:") starts with a letter.
        var start = 0;
        while (start < token.Length && char.IsAsciiDigit(token[start])) start++;
        return start < token.Length && token[start] is '/' or '\\' ? token[start..] : token;
    }

    private static bool LooksLikePath(string token)
    {
        if (token.Length == 0) return false;
        var path = token.Replace('\\', '/');
        if (path[0] is '/' or '~') return true;
        if (HasDrive(path)) return true;
        if (HomeVariables.Any(v => token.StartsWith(v, StringComparison.OrdinalIgnoreCase))) return true;
        return path == ".." || path.StartsWith("../", StringComparison.Ordinal) || path.Contains("/../", StringComparison.Ordinal) || path.EndsWith("/..", StringComparison.Ordinal);
    }

    private static bool HasDrive(string path) => path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';

    private static string Resolve(string token, string cwd, string homeDirectory)
    {
        var path = token;
        if (HomeVariables.FirstOrDefault(v => path.StartsWith(v, StringComparison.OrdinalIgnoreCase)) is { } variable)
            path = homeDirectory + path[variable.Length..];
        else if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            path = homeDirectory + path[1..];
        path = path.Replace('\\', '/');
        var folder = cwd.Replace('\\', '/');
        // Git Bash writes C:\x as /c/x; on its own, /c is the drive.
        if (HasDrive(folder) && path.Length >= 2 && path[0] == '/' && char.IsAsciiLetter(path[1]) && (path.Length == 2 || path[2] == '/'))
            path = path[1] + ":/" + path[2..];
        // "/x" on a drive-letter folder is the root of that drive; "a/b" is under the folder.
        if (path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal) && HasDrive(folder) && !HarmlessPaths.Contains(path))
            path = folder[..2] + path;
        else if (!path.StartsWith('/') && !path.StartsWith('~') && !HasDrive(path))
            path = folder.TrimEnd('/') + "/" + path;
        return Standardize(path);
    }

    /// <summary>Forward slashes, without <c>.</c>, <c>..</c> and repeated slashes; the file system is not touched.</summary>
    private static string Standardize(string path)
    {
        path = path.Replace('\\', '/');
        var prefix = path.StartsWith("//", StringComparison.Ordinal) ? "//" : path.StartsWith('/') ? "/" : "";
        if (HasDrive(path)) { prefix = path[..2] + "/"; path = path[2..]; }
        var parts = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(part);
        }
        return prefix + string.Join('/', parts);
    }

    private static bool IsInside(string path, string root)
    {
        var folder = Standardize(root);
        if (folder.Length == 0) return false;
        // Windows folders are case-insensitive; a Unix-style root (tests, demo) is not.
        var comparison = HasDrive(folder) || folder.StartsWith("//", StringComparison.Ordinal) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.Equals(folder, comparison) || path.StartsWith(folder.TrimEnd('/') + "/", comparison);
    }
}

/// <summary>
/// The gate every "allow" goes through (<see cref="Store.LocalAgentStore.ApprovalGate"/>): true when
/// no verification is due, or the person passed it. Failing, cancelling or an error is false.
/// </summary>
public sealed class ApprovalVerification(Func<bool> enabled, Func<Task<bool>> verify, string homeDirectory)
{
    public async Task<bool> AllowsAsync(LocalApproval approval, LocalSessionInfo? session, LocalDecision decision)
    {
        if (!ApprovalAuthenticationPolicy.RequiresAuthentication(decision, approval, session, enabled(), homeDirectory)) return true;
        return await verify();
    }
}
