using System.Data.Common;
using Amazon.S3;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocMind.Api.Endpoints;

public static class OperationalProbes
{
    public static void MapOperationalProbes(this WebApplication app)
    {
        app.MapGet("/health/live", () => Results.Ok());
        app.MapGet("/health/ready", (Delegate)CheckReadinessAsync);
    }

    private static async Task<IResult> CheckReadinessAsync(HttpContext context)
    {
        if (await context.RequestServices.GetRequiredService<PdfEngineReadiness>().GetUnavailableReasonAsync(context.RequestAborted) is { } reason)
            return Results.Json(new { code = "OCR_ENGINE_UNAVAILABLE", error = reason }, statusCode: 503);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));

        var storageReadiness = context.RequestServices.GetService<IObjectStorageReadiness>();
        if (storageReadiness is not null)
        {
            try
            {
                await storageReadiness.CheckReadinessAsync(deadline.Token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AmazonS3Exception
                or HttpRequestException or TimeoutException or NotSupportedException
                || ex is OperationCanceledException && !context.RequestAborted.IsCancellationRequested)
            {
                return Results.Json(new { code = "STORAGE_UNAVAILABLE", error = "Object storage is unavailable." }, statusCode: 503);
            }
        }

        var db = context.RequestServices.GetService<DocMindDbContext>();
        if (db is null)
            return Results.Ok();

        try
        {
            await db.Database.OpenConnectionAsync(deadline.Token);
            try
            {
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'vector')";
                command.CommandTimeout = 3;
                return await command.ExecuteScalarAsync(deadline.Token) is true
                    ? Results.Ok()
                    : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
        catch (Exception ex) when (ex is DbException or TimeoutException
            || ex is InvalidOperationException { InnerException: DbException or TimeoutException }
            || ex is OperationCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
}
