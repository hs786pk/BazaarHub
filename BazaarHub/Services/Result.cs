namespace BazaarHub.Services;

/// <summary>
/// One success/failure shape for services. <see cref="Value"/> is set only when <see cref="Ok"/> is true.
/// </summary>
public sealed record Result<T>(bool Ok, string Message, T? Value = default)
{
    public static Result<T> Success(string message, T? value = default) => new(true, message, value);

    public static Result<T> Failure(string message) => new(false, message);
}
