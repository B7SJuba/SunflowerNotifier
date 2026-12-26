
namespace SunflowerNotifier.Services;

public class SunflowerApiRateLimitException : Exception
{
    public TimeSpan? RetryAfter { get; }

    public SunflowerApiRateLimitException(
        TimeSpan? retryAfter)
        : base("Sunflower Land API rate limit exceeded (HTTP 429).")
    {
        RetryAfter = retryAfter;
    }
}
