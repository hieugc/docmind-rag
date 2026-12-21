using System.Diagnostics;
using DocMind.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace DocMind.Infrastructure.Parsing;

public sealed class LegacyDocParser(DocxDocumentParser docxParser, ILogger<LegacyDocParser> logger) : IDocumentParser
{
    private static readonly SemaphoreSlim Slots = new(2, 2);

    public bool CanParse(string fileName, string contentType)
        => Path.GetExtension(fileName).Equals(".doc", StringComparison.OrdinalIgnoreCase)
           || contentType.Equals("application/msword", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        await Slots.WaitAsync(ct);
        DirectoryInfo? workspace = null;
        try
        {
            workspace = Directory.CreateTempSubdirectory("docmind-doc-");
            var source = Path.Combine(workspace.FullName, "input.doc");
            await using (var file = File.Create(source))
                await content.CopyToAsync(file, ct);

            var startInfo = new ProcessStartInfo("soffice") { WorkingDirectory = workspace.FullName };
            foreach (var argument in new[]
            {
                $"-env:UserInstallation={new Uri(Path.Combine(workspace.FullName, "profile")).AbsoluteUri}",
                "--headless", "--convert-to", "docx", "--outdir", workspace.FullName, source
            })
            {
                startInfo.ArgumentList.Add(argument);
            }

            await BoundedParserProcess.RunAsync(startInfo, "LibreOffice (soffice)", TimeSpan.FromSeconds(15), ct);
            var output = Path.Combine(workspace.FullName, "input.docx");
            if (!File.Exists(output))
                throw new InvalidDataException("LibreOffice did not produce a DOCX file.");

            await using var converted = File.OpenRead(output);
            return await docxParser.ParseAsync(converted, fileName, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Legacy DOC conversion failed.");
            throw;
        }
        finally
        {
            try
            {
                workspace?.Delete(recursive: true);
            }
            finally
            {
                Slots.Release();
            }
        }
    }
}
