namespace SunflowerNotifier.Services;

public class TelegramAccessService
{
    private readonly HashSet<long> _allowedUserIds;

    public TelegramAccessService(IConfiguration configuration)
    {
        _allowedUserIds = configuration
            .GetSection("Telegram:AllowedUserIds")
            .Get<long[]>()
            ?.ToHashSet() ?? new HashSet<long>();

        var maxSubscribers = configuration.GetValue<int>(
            "Telegram:MaxSubscribers", 2);

        if (_allowedUserIds.Count > maxSubscribers)
        {
            throw new InvalidOperationException(
                "Allowed Telegram users exceed MaxSubscribers.");
        }
    }

    public bool IsAuthorized(long userId)
    {
        return _allowedUserIds.Contains(userId);
    }
}