namespace UrlShortener.Application.Common;

public enum ErrorKind
{
    Validation,      // 400
    Unauthenticated, // 401
    Forbidden,       // 403 (access)
    Blocked,         // 403 (destination)
    NotFound,        // 404
    Conflict,        // 409
    QuotaExceeded,   // 429
    Unavailable,     // 503
}

/// <summary>A stable, machine-readable error. <see cref="Code"/> is part of the public API contract.</summary>
public sealed record AppError(ErrorKind Kind, string Code, string Message, TimeSpan? RetryAfter = null)
{
    public static AppError Validation(string code, string message) => new(ErrorKind.Validation, code, message);
    public static AppError Forbidden(string message) => new(ErrorKind.Forbidden, "forbidden", message);
    public static AppError Unauthenticated(string message) => new(ErrorKind.Unauthenticated, "unauthenticated", message);
    public static AppError NotFound(string message = "Short link not found.") => new(ErrorKind.NotFound, "not_found", message);
    public static AppError Unavailable(string code, string message, TimeSpan? retryAfter = null) => new(ErrorKind.Unavailable, code, message, retryAfter);
}

public readonly struct Result<T>
{
    private Result(T? value, AppError? error)
    {
        Value = value;
        Error = error;
    }

    public T? Value { get; }

    public AppError? Error { get; }

    public bool IsSuccess => Error is null;

    public static implicit operator Result<T>(T value) => new(value, null);

    public static implicit operator Result<T>(AppError error) => new(default, error);
}

/// <summary>Thrown by adapters when the authoritative mapping store cannot answer (timeout, throttling, outage).</summary>
public sealed class DataStoreUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Thrown by the regional cache adapter on timeout, error or open circuit. Never means "miss".</summary>
public sealed class CacheUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Thrown when no ID block can be obtained (SQL unavailable or slot exhausted).</summary>
public sealed class IdAllocationUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
