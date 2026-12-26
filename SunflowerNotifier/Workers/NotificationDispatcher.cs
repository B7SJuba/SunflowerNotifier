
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
                var group =
                    await _eventRepository.TryGetNextOutboxGroupAsync(
                        stoppingToken);

                if (group == null)
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(2),
                        stoppingToken);

                    continue;
                }

                await SendGroupedNotificationAsync(
                    group,
                    stoppingToken);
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

    private async Task SendGroupedNotificationAsync(
        NotificationOutboxGroup group,
        CancellationToken cancellationToken)
    {
        if (group.Items.Count == 0)
            return;

        // Group resources by name and count them.
        var resourceSummary = group.Items
            .GroupBy(
                item => item.Name,
                StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key)
            .Select(g => new
            {
                Name = g.Key,
                Count = g.Count()
            })
            .ToList();

        var resourceLines = string.Join(
            "\n",
            resourceSummary.Select(resource =>
                $"• {resource.Name}: {resource.Count} ready"));

        var totalResources = group.Items.Count;

        var message = $"""
            🌻 Sunflower Land

            Your resources are ready!

            🏷 Category: {group.Category}

            {resourceLines}

            📦 Total: {totalResources}

            🌾 Farm ID: {group.FarmId}
            """;

        _logger.LogInformation(
            "Sending grouped notification. User: {UserId}, Farm: {FarmId}, Category: {Category}, Resources: {Count}",
            group.TelegramUserId,
            group.FarmId,
            group.Category,
            totalResources);

        try
        {
            await _bot.SendMessage(
                chatId: group.TelegramUserId,
                text: message,
                cancellationToken: cancellationToken);

            await _eventRepository.MarkOutboxGroupDeliveredAsync(
                group,
                cancellationToken);

            _logger.LogInformation(
                "Grouped notification delivered. User: {UserId}, Farm: {FarmId}, Category: {Category}, Resources: {Count}",
                group.TelegramUserId,
                group.FarmId,
                group.Category,
                totalResources);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to send grouped notification. User: {UserId}, Farm: {FarmId}, Category: {Category}",
                group.TelegramUserId,
                group.FarmId,
                group.Category);

            await _eventRepository.RecordOutboxGroupFailureAsync(
                group,
                ex.Message,
                cancellationToken);
        }
    }
}
