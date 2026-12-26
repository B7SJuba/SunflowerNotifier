
using SunflowerNotifier.Data;
using Telegram.Bot;

namespace SunflowerNotifier.Workers;

public class NotificationDispatcher : BackgroundService
{
    private readonly ITelegramBotClient _bot;
    private readonly FarmEventRepository _eventRepository;
    private readonly ILogger<NotificationDispatcher> _logger;

    public NotificationDispatcher(
        ITelegramBotClient bot,
        FarmEventRepository eventRepository,
        ILogger<NotificationDispatcher> logger)
    {
        _bot = bot;
        _eventRepository = eventRepository;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Notification dispatcher started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var notification =
                    await _eventRepository.TryGetNextOutboxItemAsync(
                        stoppingToken);

                if (notification == null)
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(2),
                        stoppingToken);

                    continue;
                }

                _logger.LogInformation(
                    "Sending notification {NotificationId} to Telegram user {TelegramUserId}",
                    notification.Id,
                    notification.TelegramUserId);

                var message = $"""
                    🌻 *Sunflower Land Notification*

                    Your resource is ready!

                    📦 Resource: {notification.Name}
                    🏷 Category: {notification.Category}
                    🌾 Farm ID: {notification.FarmId}
                    """;

                try
                {
                    await _bot.SendMessage(
                        chatId: notification.TelegramUserId,
                        text: message,
                        cancellationToken: stoppingToken);

                    await _eventRepository.MarkOutboxDeliveredAsync(
                        notification.Id,
                        stoppingToken);

                    _logger.LogInformation(
                        "Notification {NotificationId} successfully sent to {TelegramUserId}",
                        notification.Id,
                        notification.TelegramUserId);
                }
                catch (OperationCanceledException)
                    when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var attempts = notification.Attempts + 1;

                    _logger.LogError(
                        ex,
                        "Failed to send notification {NotificationId} to {TelegramUserId}. Attempt {Attempts}",
                        notification.Id,
                        notification.TelegramUserId,
                        attempts);

                    await _eventRepository.RecordOutboxFailureAsync(
                        notification.Id,
                        attempts,
                        ex.Message,
                        stoppingToken);
                }
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Notification dispatcher encountered an unexpected error.");

                await Task.Delay(
                    TimeSpan.FromSeconds(5),
                    stoppingToken);
            }
        }

        _logger.LogInformation(
            "Notification dispatcher stopped.");
    }
}
