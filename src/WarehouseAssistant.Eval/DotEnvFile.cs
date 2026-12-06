namespace WarehouseAssistant.Eval;

/// <summary>
/// Reads a simple KEY=VALUE file (git-ignored) so API keys can live on disk instead of being typed into a shell or a chat.
/// Keys use configuration names: <c>Embedding__ApiKey=...</c> becomes <c>Embedding:ApiKey</c>.
/// Real environment variables and command-line options still take precedence over this file.
/// </summary>
public static class DotEnvFile
{
    public static Dictionary<string, string?> Load(string path) => Parse(File.ReadAllText(path));

    public static Dictionary<string, string?> Parse(string text)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var lineNumber = 0;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ", StringComparison.Ordinal)) line = line["export ".Length..].TrimStart();

            var eq = line.IndexOf('=');
            // The message names the line, never its content: this file holds secrets.
            if (eq < 1) throw new FormatException($"Line {lineNumber} is not KEY=VALUE.");

            var key = line[..eq].Trim().Replace("__", ":");
            var value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'') value = value[1..^1];
            result[key] = value;
        }
        return result;
    }
}
