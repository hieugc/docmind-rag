using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Infrastructure.Auth;

namespace DocMind.Api.Endpoints;

internal static class ExchangeRateEndpoints
{
    internal static void MapExchangeRateEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPut("/api/admin/fx-rates", async (ExchangeRateRequest request, HttpContext context,
            IExchangeRateStore store, TimeProvider clock, CancellationToken ct) =>
        {
            // DemoBypass is not authorization to publish a global financial input.
            if (context.Items[AuthItemKeys.Claims] is not AuthClaimPayload { Role: nameof(AccountRole.Admin) })
                return Results.Json(new { code = "admin_required" }, statusCode: 403);

            var from = QuoteCurrencyConversion.NormalizeCurrency(request.From);
            var to = QuoteCurrencyConversion.NormalizeCurrency(request.To);
            var source = request.Source?.Trim();
            if (from is null || to is null || from == to || request.EffectiveDate == default
                || request.Rate <= 0 || request.Rate >= 1_000_000_000_000m
                || decimal.Round(request.Rate, 8) != request.Rate
                || string.IsNullOrEmpty(source) || source.Length > 128 || source.Any(char.IsControl))
                return Results.BadRequest(new { code = "invalid_exchange_rate" });

            var revision = await store.PublishGlobalAsync(new ExchangeRate
            {
                BaseCurrency = from, QuoteCurrency = to, Rate = request.Rate,
                EffectiveDate = request.EffectiveDate, Source = source, CreatedAtUtc = clock.GetUtcNow()
            }, ct);
            return revision is null
                ? Results.Conflict(new { code = "exchange_rate_write_conflict" })
                : Results.Ok(revision);
        });
    }

    private sealed record ExchangeRateRequest(string? From, string? To, decimal Rate, DateOnly EffectiveDate, string? Source);
}
