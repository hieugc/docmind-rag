using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace DocMind.Infrastructure.Parsing;

public sealed class OnnxDocLayoutDetector : ILayoutDetector, IRawLayoutDetector, IDisposable
{
    private static readonly string[] Classes = ["title", "plain_text", "abandon", "figure", "figure_caption",
        "table", "table_caption", "table_footnote", "isolate_formula", "formula_caption"];
    private readonly InferenceSession? session;
    private readonly SemaphoreSlim runGate = new(Math.Clamp(Environment.ProcessorCount >= 4 ? 2 : 1, 1, 2));
    private readonly string inputName = "images";
    private readonly int width = 1024;
    private readonly int height = 1024;
    private readonly IOptions<IngestionOptions> _options;
    private readonly ISystemSettingsProvider? _settingsProvider;
    public string? UnavailableReason { get; }

    public OnnxDocLayoutDetector(IOptions<IngestionOptions> options, ISystemSettingsProvider? settingsProvider = null)
    {
        _options = options;
        _settingsProvider = settingsProvider;
        var path = options.Value.LayoutModelPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            UnavailableReason = "Layout model doclayout_yolo.onnx is missing.";
            return;
        }
        try
        {
            using var sessionOpts = new Microsoft.ML.OnnxRuntime.SessionOptions
            {
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                InterOpNumThreads = 1,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };
            session = new InferenceSession(path, sessionOpts);
            var input = session.InputMetadata.Single();
            inputName = input.Key;
            var dimensions = input.Value.Dimensions;
            if (dimensions.Length != 4 || dimensions[1] != 3 || input.Value.ElementType != typeof(float))
                throw new InvalidDataException("Expected float RGB NCHW input.");
            height = dimensions[2] > 0 ? dimensions[2] : 1024;
            width = dimensions[3] > 0 ? dimensions[3] : 1024;
            if (width > 4096 || height > 4096) throw new InvalidDataException("Layout input exceeds budget.");
            var output = session.OutputMetadata.First().Value.Dimensions;
            // Official DocStructBench ONNX exports mark dynamic batch/box/column dims as -1 in metadata.
            if (output.Length != 3 || (output[^1] != 6 && output[^1] != -1))
                throw new InvalidDataException("Expected YOLOv10 output [1,N,6].");
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or InvalidDataException or InvalidOperationException)
        {
            session?.Dispose();
            session = null;
            UnavailableReason = "Layout model cannot load or has an unsupported tensor contract.";
        }
    }

    public async Task<IReadOnlyList<LayoutRegion>> DetectAsync(byte[] pagePng, CancellationToken ct = default)
        => (await DetectAllAsync(pagePng, ct)).Where(r => !r.IsNoise).Distinct().ToArray();

    public async Task<IReadOnlyList<LayoutRegion>> DetectAllAsync(byte[] pagePng, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (session is null) throw new InvalidOperationException(UnavailableReason);
        var confThreshold = (float)(_settingsProvider is not null
            ? (await _settingsProvider.GetCurrentAsync(ct)).LayoutConfidenceThreshold
            : _options.Value.LayoutConfidenceThreshold);
        using var image = SKBitmap.Decode(pagePng) ?? throw new InvalidDataException("Invalid layout image.");
        var gain = Math.Min((double)width / image.Width, (double)height / image.Height);
        var resizedWidth = (int)Math.Round(image.Width * gain);
        var resizedHeight = (int)Math.Round(image.Height * gain);
        var left = (width - resizedWidth) / 2;
        var top = (height - resizedHeight) / 2;
        using var resized = image.Resize(new SKImageInfo(resizedWidth, resizedHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul),
            new SKSamplingOptions(SKFilterMode.Linear)) ?? throw new InvalidDataException("Cannot resize layout image.");
        var tensor = new DenseTensor<float>(new[] { 1, 3, height, width });
        tensor.Fill(114f / 255);
        var pixels = resized.GetPixelSpan();
        for (var y = 0; y < resizedHeight; y++)
        {
            var rowOffset = y * resizedWidth * 4;
            for (var x = 0; x < resizedWidth; x++)
            {
                var p = rowOffset + x * 4;
                tensor[0, 0, y + top, x + left] = pixels[p] / 255f;
                tensor[0, 1, y + top, x + left] = pixels[p + 1] / 255f;
                tensor[0, 2, y + top, x + left] = pixels[p + 2] / 255f;
            }
        }
        using var run = new RunOptions();
        using var cancellation = ct.Register(() => run.Terminate = true);
        await runGate.WaitAsync(ct);
        using var outputs = await Task.Run(() =>
        {
            try
            {
                return session.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)], session.OutputMetadata.Keys.ToArray(), run);
            }
            finally
            {
                runGate.Release();
            }
        }, ct);
        var predictions = outputs.First().AsTensor<float>();
        if (predictions.Dimensions.Length != 3 || predictions.Dimensions[0] < 1 || predictions.Dimensions[2] != 6)
            throw new InvalidDataException("Expected YOLOv10 output [1,N,6].");
        var regions = new List<LayoutRegion>();
        for (var i = 0; i < predictions.Dimensions[1]; i++)
        {
            var confidence = predictions[0, i, 4];
            var category = predictions[0, i, 5];
            if (!float.IsFinite(confidence) || confidence < confThreshold || confidence > 1 ||
                !float.IsFinite(category) || category != MathF.Truncate(category) || category < 0 || category >= Classes.Length) continue;
            var x1 = Math.Clamp((predictions[0, i, 0] - left) / gain, 0, image.Width);
            var y1 = Math.Clamp((predictions[0, i, 1] - top) / gain, 0, image.Height);
            var x2 = Math.Clamp((predictions[0, i, 2] - left) / gain, 0, image.Width);
            var y2 = Math.Clamp((predictions[0, i, 3] - top) / gain, 0, image.Height);
            if (!double.IsFinite(x1 + y1 + x2 + y2) || x2 <= x1 || y2 <= y1) continue;
            regions.Add(new LayoutRegion(Classes[(int)category], x1, y1, x2, y2, confidence));
        }
        ct.ThrowIfCancellationRequested();
        return regions.ToArray();
    }

    public void Dispose()
    {
        session?.Dispose();
        runGate.Dispose();
    }
}
