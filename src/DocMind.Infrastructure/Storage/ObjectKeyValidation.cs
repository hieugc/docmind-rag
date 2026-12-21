namespace DocMind.Infrastructure.Storage;

internal static class ObjectKeyValidation
{
    public static void Validate(string key, bool isPrefix = false)
    {
        if (isPrefix)
        {
            if (!key.EndsWith('/')) throw new ArgumentException("Expected an object directory prefix.", nameof(key));
            key = key[..^1];
        }

        if (key.Length is 0 or > 512 || key.Split('/').Any(segment =>
            segment is "" or "." or ".." || segment.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))))
        {
            throw new ArgumentException("The object key is invalid.", nameof(key));
        }
    }
}
