namespace Altlas.Tools;

/// <summary>
/// Searches file contents using grep-like pattern matching.
/// </summary>
public sealed class GrepTool
{
    private readonly string _workingDirectory;

    public GrepTool(string workingDirectory)
    {
        _workingDirectory = workingDirectory;
    }

    /// <summary>
    /// Searches file contents using a regex pattern.
    /// </summary>
    /// <param name="pattern">Regex pattern to search for.</param>
    /// <param name="path">Directory to search in. Default: "." (working directory).</param>
    /// <param name="include">File name glob filter. Default: "*" (all files).</param>
    /// <param name="maxResults">Maximum number of results. Default: 50.</param>
    /// <param name="showLineNumbers">If true, prefix each result with "file:line: " format. Default: true.</param>
    public Task<string> Search(
        string pattern,
        string path = ".",
        string include = "*",
        int maxResults = 50,
        bool showLineNumbers = true)
    {
        var searchPath = Path.IsPathRooted(path)
            ? path
            : Path.Combine(_workingDirectory, path);

        if (!Directory.Exists(searchPath))
            return Task.FromResult($"[ERROR] Directory not found: {searchPath}");

        var results = new List<string>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchType = MatchType.Simple,
        };

        var regex = new System.Text.RegularExpressions.Regex(
            pattern,
            System.Text.RegularExpressions.RegexOptions.Compiled);

        var files = Directory.EnumerateFiles(searchPath, include, options);

        foreach (var file in files)
        {
            if (results.Count >= maxResults) break;

            try
            {
                var lines = File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (results.Count >= maxResults) break;

                    if (regex.IsMatch(lines[i]))
                    {
                        var relativePath = Path.GetRelativePath(_workingDirectory, file);
                        var line = showLineNumbers
                            ? $"{relativePath}:{i + 1}: {lines[i]}"
                            : $"{relativePath}: {lines[i]}";
                        results.Add(line);
                    }
                }
            }
            catch { /* skip unreadable files */ }
        }

        if (results.Count == 0)
            return Task.FromResult($"[No matches found for '{pattern}' in {searchPath}]");

        return Task.FromResult(string.Join("\n", results));
    }
}
