using System.ClientModel;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;

namespace DocMind.Api.Endpoints;

public static class EndpointHelpers
{
    public static string? ResolveSampleDocsDirectory(IHostEnvironment env)
    {
        string[] candidates =
        [
            Path.GetFullPath(Path.Combine(env.ContentRootPath, "docs", "sample-docs")),
            Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "..", "docs", "sample-docs")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "docs", "sample-docs"))
        ];
        return candidates.FirstOrDefault(Directory.Exists);
    }
    public static void SetPrivateContentHeaders(HttpResponse response)
    {
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.CacheControl = "private, no-store";
    }

    public static IResult MapReOcrException(Exception ex) => ex switch
    {
        AccountTotalOcrQuotaException totalQuota => Results.Json(
            new { error = totalQuota.Message, code = "account_ocr_limit_exceeded" },
            statusCode: StatusCodes.Status429TooManyRequests),
        OcrQuotaExceededException quota => Results.Json(
            new { error = quota.Message, code = "ocr_quota_exceeded", quota.ResetAtUtc },
            statusCode: StatusCodes.Status429TooManyRequests),
        InvalidOperationException op => Results.BadRequest(
            new { error = op.Message, code = "re_ocr_invalid" }),
        InvalidDataException data => Results.BadRequest(
            new { error = data.Message.Length > 200 ? data.Message[..200] : data.Message, code = "re_ocr_invalid_data" }),
        TimeoutException => Results.Json(
            new { error = "Vision OCR timed out while re-processing this page. Try lowering MaxRegionsPerBatch or increasing VisionOcrTimeoutSeconds.", code = "ocr_timeout" },
            statusCode: StatusCodes.Status504GatewayTimeout),
        HttpRequestException => Results.Json(
            new { error = "AI provider endpoint is unreachable. Check BaseUrl or provider status in Admin Settings.", code = "provider_unreachable" },
            statusCode: StatusCodes.Status503ServiceUnavailable),
        ClientResultException { InnerException: HttpRequestException } => Results.Json(
            new { error = "AI provider endpoint is unreachable. Check BaseUrl or provider status in Admin Settings.", code = "provider_unreachable" },
            statusCode: StatusCodes.Status503ServiceUnavailable),
        ClientResultException { Status: 429 } => Results.Json(
            new { error = "AI provider rate limit exceeded (HTTP 429). Retry shortly or switch OCR model in Admin Settings.", code = "provider_rate_limited" },
            statusCode: StatusCodes.Status429TooManyRequests),
        ClientResultException { Status: var status } when status > 0 => Results.Json(
            new
            {
                error = status is 401 or 403
                    ? $"AI provider authentication failed (HTTP {status}). Check configured API key."
                    : $"AI provider request failed (HTTP {status}).",
                code = $"provider_http_{status}"
            },
            statusCode: StatusCodes.Status502BadGateway),
        _ => Results.Json(
            new { error = "Re-OCR failed due to an unexpected provider error.", code = "re_ocr_failed" },
            statusCode: StatusCodes.Status502BadGateway)
    };

    public static IResult MapQuotaFailure(QuotaCheckResult check)
    {
        var status = check.ErrorCode == "quota_exceeded"
            ? StatusCodes.Status429TooManyRequests
            : StatusCodes.Status401Unauthorized;
        return Results.Json(new
        {
            error = check.ErrorCode switch
            {
                "quota_exceeded" => "Daily request quota exceeded.",
                "account_expired" => "Recruiter account has expired.",
                _ => "Recruiter account is revoked or invalid."
            },
            code = check.ErrorCode,
            resetAtUtc = check.ResetAtUtc,
            expiresAtUtc = check.ExpiresAtUtc
        }, statusCode: status);
    }
}
