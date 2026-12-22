using DocMind.Application.Abstractions;

namespace DocMind.Api.Endpoints;

public static class EndpointHelpers
{
    public static void SetPrivateContentHeaders(HttpResponse response)
    {
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.CacheControl = "private, no-store";
    }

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
