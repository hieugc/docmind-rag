using System.Text;

namespace DocMind.Application.Services;

public static class DocumentVersionKey
{
    public static string FromFileName(string fileName)
    {
        var basename = Path.GetFileName(fileName.Replace('\\', '/')).Trim(' ').Normalize(NormalizationForm.FormKC);
        return string.Create(basename.Length, basename, static (chars, value) =>
        {
            for (var index = 0; index < value.Length; index++)
                chars[index] = char.IsAsciiLetterLower(value[index]) ? char.ToUpperInvariant(value[index]) : value[index];
        });
    }
}
