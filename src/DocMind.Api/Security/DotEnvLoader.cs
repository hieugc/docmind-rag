namespace DocMind.Api.Security;

public static class DotEnvLoader
{
    public static void LoadEnvLocal(string contentRootPath)
    {
        var candidates = new[]
        {
            Path.Combine(contentRootPath, ".env.local"),
            Path.GetFullPath(Path.Combine(contentRootPath, "..", "..", ".env.local"))
        };

        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            foreach (var rawLine in File.ReadAllLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                var eqIdx = line.IndexOf('=');
                if (eqIdx <= 0) continue;

                var key = line[..eqIdx].Trim();
                var value = line[(eqIdx + 1)..].Trim();
                if (value.Length >= 2 &&
                    ((value.StartsWith('"') && value.EndsWith('"')) ||
                     (value.StartsWith('\'') && value.EndsWith('\''))))
                {
                    value = value[1..^1];
                }
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value)) continue;

                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
                {
                    Environment.SetEnvironmentVariable(key, value);
                }
            }
            break;
        }
    }
}
