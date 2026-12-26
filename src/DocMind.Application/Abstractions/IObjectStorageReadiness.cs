namespace DocMind.Application.Abstractions;

public interface IObjectStorageReadiness
{
    Task CheckReadinessAsync(CancellationToken ct = default);
}
