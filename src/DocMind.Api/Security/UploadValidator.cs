namespace DocMind.Api.Security;

public static class UploadValidator
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".xlsx", ".csv", ".md", ".markdown", ".txt", ".png", ".jpg", ".jpeg", ".webp"
    };

    public static async Task<(bool IsValid, string? Error)> ValidateAsync(IFormFile file, CancellationToken ct)
    {
        var ext = Path.GetExtension(file.FileName);
        if (string.IsNullOrWhiteSpace(ext) || !AllowedExtensions.Contains(ext))
        {
            return (false, $"Unsupported file extension '{ext}'.");
        }

        var header = new byte[12];
        await using var stream = file.OpenReadStream();
        var read = await stream.ReadAsync(header.AsMemory(0, header.Length), ct);
        if (read == 0)
        {
            return (false, "Uploaded file is empty.");
        }

        var valid = ext.ToLowerInvariant() switch
        {
            ".pdf" => read >= 4 && header[0] == 0x25 && header[1] == 0x50 && header[2] == 0x44 && header[3] == 0x46, // %PDF
            ".png" => read >= 8 && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47,
            ".jpg" or ".jpeg" => read >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF,
            ".webp" => read >= 12 && header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46
                                  && header[8] == 0x57 && header[9] == 0x45 && header[10] == 0x42 && header[11] == 0x50,
            ".docx" or ".xlsx" => read >= 2 && header[0] == 0x50 && header[1] == 0x4B, // PK zip
            _ => !header.Take(read).Contains((byte)0) // text formats (.csv, .md, .txt) must not contain NUL bytes
        };

        return valid
            ? (true, null)
            : (false, $"File content does not match expected '{ext}' signature.");
    }
}
