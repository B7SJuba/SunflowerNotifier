
using Microsoft.Data.Sqlite;
using SunflowerNotifier.Data;
using SunflowerNotifier.Services;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace SunflowerNotifier.Telegram;

public class TelegramBotWorker : BackgroundService
{
    private readonly ITelegramBotClient _bot;
    private readonly TelegramAccessService _accessService;
    private readonly TelegramUserRepository _userRepository;
    private readonly ResourcePreferenceRepository _preferenceRepository;
    private readonly FarmApiClient _farmApiClient;
    private readonly ILogger<TelegramBotWorker> _logger;

    private int _offset;

    public TelegramBotWorker(
        ITelegramBotClient bot,
        TelegramAccessService accessService,
        TelegramUserRepository userRepository,
        ResourcePreferenceRepository preferenceRepository,
        FarmApiClient farmApiClient,
        ILogger<TelegramBotWorker> logger)
    {
        _bot = bot;
        _accessService = accessService;
        _userRepository = userRepository;
        _preferenceRepository = preferenceRepository;
        _farmApiClient = farmApiClient;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        _logger.LogInformation("Telegram bot started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var updates = await _bot.GetUpdates(
                    offset: _offset,
                    limit: 100,
                    timeout: 30,
                    allowedUpdates:
                    [
                        UpdateType.Message,
                        UpdateType.CallbackQuery
                    ],
                    cancellationToken: stoppingToken
                );

                foreach (var update in updates)
                {
                    _offset = update.Id + 1;

                    if (update.CallbackQuery is not null)
                    {
                        await HandleCallbackQueryAsync(
                            update.CallbackQuery,
                            stoppingToken
                        );

                        continue;
                    }

                    if (update.Message is not null)
                    {
                        await HandleMessageAsync(
                            update.Message,
                            stoppingToken
                        );
                    }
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
                    "Error while processing Telegram updates."
                );

                await Task.Delay(
                    TimeSpan.FromSeconds(5),
                    stoppingToken
                );
            }
        }
    }

    // =========================================================
    // MESSAGE HANDLING
    // =========================================================

    private async Task HandleMessageAsync(
        Message message,
        CancellationToken cancellationToken)
    {
        if (message.From is null ||
            message.Chat.Type != ChatType.Private ||
            string.IsNullOrWhiteSpace(message.Text))
        {
            return;
        }

        long telegramUserId = message.From.Id;
        long chatId = message.Chat.Id;

        string text = message.Text.Trim();

        string command = text
            .Split(' ', 2)[0]
            .Split('@')[0]
            .ToLowerInvariant();

        // /id is available to everyone.
        if (command == "/id")
        {
            await SendMessageAsync(
                chatId,
                $"Your Telegram ID is: `{telegramUserId}`",
                cancellationToken
            );

            return;
        }

        // All other commands require authorization.
        if (!_accessService.IsAuthorized(telegramUserId))
        {
            await SendMessageAsync(
                chatId,
                "Sorry, this bot is private and you are not authorized.",
                cancellationToken
            );

            return;
        }

        switch (command)
        {
            case "/start":
                await HandleStartAsync(
                    chatId,
                    telegramUserId,
                    cancellationToken
                );
                return;

            case "/help":
                await SendHelpAsync(chatId, cancellationToken);
                return;

            case "/farm":
                await HandleFarmAsync(
                    chatId,
                    telegramUserId,
                    cancellationToken
                );
                return;

            case "/changefarm":
                await HandleChangeFarmAsync(
                    chatId,
                    telegramUserId,
                    cancellationToken
                );
                return;

            case "/status":
                await HandleStatusAsync(
                    chatId,
                    telegramUserId,
                    cancellationToken
                );
                return;

            case "/resources":
                await HandleResourcesAsync(
                    chatId,
                    telegramUserId,
                    cancellationToken
                );
                return;
        }

        // If the user is waiting to enter a farm ID,
        // interpret their message as the farm ID.
        var user = await _userRepository.GetUserAsync(
            telegramUserId,
            cancellationToken
        );

        if (user?.IsAwaitingFarmId == true)
        {
            await RegisterFarmAsync(
                chatId,
                telegramUserId,
                text,
                cancellationToken
            );

            return;
        }

        await SendMessageAsync(
            chatId,
            "I didn't recognize that command. Send /help to see the available commands.",
            cancellationToken
        );
    }

    // =========================================================
    // RESOURCE PREFERENCES
    // =========================================================

    private async Task HandleResourcesAsync(
        long chatId,
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        var preferences =
            await _preferenceRepository.GetPreferencesAsync(
                telegramUserId);

        var keyboard = BuildResourceKeyboard(preferences);

        await SendMessageAsync(
            chatId,
            GetResourceSettingsText(),
            cancellationToken,
            keyboard
        );
    }

    private async Task HandleCallbackQueryAsync(
        CallbackQuery callbackQuery,
        CancellationToken cancellationToken)
    {
        long telegramUserId = callbackQuery.From.Id;

        // Verify authorization.
        if (!_accessService.IsAuthorized(telegramUserId))
        {
            await _bot.AnswerCallbackQuery(
                callbackQuery.Id,
                text: "You are not authorized.",
                cancellationToken: cancellationToken
            );

            return;
        }

        var message = callbackQuery.Message;

        if (message is null)
        {
            await _bot.AnswerCallbackQuery(
                callbackQuery.Id,
                text: "This message is no longer available.",
                cancellationToken: cancellationToken
            );

            return;
        }

        string? data = callbackQuery.Data;

        if (string.IsNullOrWhiteSpace(data))
        {
            await _bot.AnswerCallbackQuery(
                callbackQuery.Id,
                cancellationToken: cancellationToken
            );

            return;
        }

        try
        {
            if (data == "resource:all:on")
            {
                await _preferenceRepository.SetAllEnabledAsync(
                    telegramUserId,
                    true
                );
            }
            else if (data == "resource:all:off")
            {
                await _preferenceRepository.SetAllEnabledAsync(
                    telegramUserId,
                    false
                );
            }
            else if (data.StartsWith("resource:toggle:"))
            {
                string category =
                    data["resource:toggle:".Length..];

                var preferences =
                    await _preferenceRepository.GetPreferencesAsync(
                        telegramUserId);

                if (!preferences.TryGetValue(
                        category,
                        out bool currentlyEnabled))
                {
                    await _bot.AnswerCallbackQuery(
                        callbackQuery.Id,
                        text: "Unknown resource category.",
                        cancellationToken: cancellationToken
                    );

                    return;
                }

                await _preferenceRepository.SetCategoryEnabledAsync(
                    telegramUserId,
                    category,
                    !currentlyEnabled
                );
            }
            else
            {
                await _bot.AnswerCallbackQuery(
                    callbackQuery.Id,
                    text: "Unknown action.",
                    cancellationToken: cancellationToken
                );

                return;
            }

            // Acknowledge the button press.
            await _bot.AnswerCallbackQuery(
                callbackQuery.Id,
                cancellationToken: cancellationToken
            );

            // Retrieve updated preferences.
            var updatedPreferences =
                await _preferenceRepository.GetPreferencesAsync(
                    telegramUserId);

            var keyboard =
                BuildResourceKeyboard(updatedPreferences);

            // Refresh the existing message.
            await _bot.EditMessageText(
                chatId: message.Chat.Id,
                messageId: message.MessageId,
                text: GetResourceSettingsText(),
                replyMarkup: keyboard,
                cancellationToken: cancellationToken
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error updating resource preferences for Telegram user {TelegramUserId}.",
                telegramUserId
            );

            throw;
        }
    }

    private static string GetResourceSettingsText()
    {
        return """
            **Resource notification settings**

            Select the resources you want to receive notifications for.

            ✅ Enabled
            ❌ Disabled

            Changes are saved automatically.
            """;
    }

    private static InlineKeyboardMarkup BuildResourceKeyboard(
        Dictionary<string, bool> preferences)
    {
        var rows = new List<InlineKeyboardButton[]>();

        foreach (var category in
                 ResourcePreferenceRepository.Categories.Chunk(2))
        {
            var row = category.Select(name =>
            {
                bool enabled = preferences[name];

                string label = enabled
                    ? $"✅ {name}"
                    : $"❌ {name}";

                return InlineKeyboardButton.WithCallbackData(
                    label,
                    $"resource:toggle:{name}"
                );
            }).ToArray();

            rows.Add(row);
        }

        rows.Add(
        [
            InlineKeyboardButton.WithCallbackData(
                "✅ Enable All",
                "resource:all:on"
            ),

            InlineKeyboardButton.WithCallbackData(
                "❌ Disable All",
                "resource:all:off"
            )
        ]);

        return new InlineKeyboardMarkup(rows);
    }

    // =========================================================
    // FARM REGISTRATION
    // =========================================================

    private async Task HandleStartAsync(
        long chatId,
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        var user = await _userRepository.GetUserAsync(
            telegramUserId,
            cancellationToken
        );

        if (!string.IsNullOrWhiteSpace(user?.FarmId))
        {
            await SendMessageAsync(
                chatId,
                $"Welcome back!\n\nYour registered farm ID is: `{user.FarmId}`\n\nUse /farm to view your farm, /changefarm to register another one, or /resources to configure notifications.",
                cancellationToken
            );

            return;
        }

        await _userRepository.SetAwaitingFarmIdAsync(
            telegramUserId,
            cancellationToken: cancellationToken
        );

        await SendMessageAsync(
            chatId,
            "Welcome to Sunflower Farm Notifier!\n\nPlease send your Sunflower Land farm ID to start monitoring your farm.\n\nYou can find your farm ID in your farm's URL.",
            cancellationToken
        );
    }

    private async Task HandleFarmAsync(
        long chatId,
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        var user = await _userRepository.GetUserAsync(
            telegramUserId,
            cancellationToken
        );

        if (string.IsNullOrWhiteSpace(user?.FarmId))
        {
            await _userRepository.SetAwaitingFarmIdAsync(
                telegramUserId,
                cancellationToken: cancellationToken
            );

            await SendMessageAsync(
                chatId,
                "You haven't registered a farm yet.\n\nPlease send your farm ID.",
                cancellationToken
            );

            return;
        }

        await SendMessageAsync(
            chatId,
            $"Your registered farm ID is: `{user.FarmId}`",
            cancellationToken
        );
    }

    private async Task HandleChangeFarmAsync(
        long chatId,
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        await _userRepository.SetAwaitingFarmIdAsync(
            telegramUserId,
            isFarmChange: true,
            cancellationToken: cancellationToken
        );

        await SendMessageAsync(
            chatId,
            "Please send the new farm ID.\n\nYour current farm will remain registered until the new farm is successfully validated.",
            cancellationToken
        );
    }

    private async Task HandleStatusAsync(
        long chatId,
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        var user = await _userRepository.GetUserAsync(
            telegramUserId,
            cancellationToken
        );

        if (string.IsNullOrWhiteSpace(user?.FarmId))
        {
            await SendMessageAsync(
                chatId,
                "You don't have a registered farm yet. Use /start to register one.",
                cancellationToken
            );

            return;
        }

        await SendMessageAsync(
            chatId,
            $"**Your monitoring status**\n\nFarm ID: `{user.FarmId}`\nRegistration: Active",
            cancellationToken
        );
    }

    private async Task RegisterFarmAsync(
        long chatId,
        long telegramUserId,
        string farmId,
        CancellationToken cancellationToken)
    {
        farmId = farmId.Trim();

        if (farmId.Length > 30 ||
            farmId.Length == 0 ||
            farmId.Any(c => !char.IsAsciiDigit(c)))
        {
            await SendMessageAsync(
                chatId,
                "Invalid farm ID. Please send a numeric farm ID.",
                cancellationToken
            );

            return;
        }

        await SendMessageAsync(
            chatId,
            "Checking your farm... Please wait.",
            cancellationToken
        );

        try
        {
            var snapshot = await _farmApiClient.GetFarmAsync(
                farmId,
                cancellationToken
            );

            if (snapshot.Farm.ValueKind !=
                System.Text.Json.JsonValueKind.Object)
            {
                await SendMessageAsync(
                    chatId,
                    "I couldn't find a valid farm with that ID. Please check it and try again.",
                    cancellationToken
                );

                return;
            }

            await _userRepository.SaveFarmAsync(
                telegramUserId,
                farmId,
                cancellationToken
            );

            await SendMessageAsync(
                chatId,
                $"Your farm has been successfully registered!\n\nFarm ID: `{farmId}`\n\nYou will receive notifications when your resources are ready.\n\nUse /resources to configure which resources you want to monitor.",
                cancellationToken
            );

            _logger.LogInformation(
                "Telegram user {TelegramUserId} registered farm {FarmId}.",
                telegramUserId,
                farmId
            );
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SunflowerApiRateLimitException ex)
        {
            _logger.LogWarning(
                ex,
                "Rate limit encountered while validating farm {FarmId}.",
                farmId
            );

            await SendMessageAsync(
                chatId,
                "The Sunflower Land API is temporarily rate-limiting requests. Please try registering your farm again shortly.",
                cancellationToken
            );
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not validate farm {FarmId}.",
                farmId
            );

            await SendMessageAsync(
                chatId,
                "I couldn't retrieve that farm. Please check the farm ID and try again.",
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error validating farm {FarmId}.",
                farmId
            );

            await SendMessageAsync(
                chatId,
                "Something went wrong while checking your farm. Please try again later.",
                cancellationToken
            );
        }
    }

    // =========================================================
    // HELP
    // =========================================================

    private async Task SendHelpAsync(
        long chatId,
        CancellationToken cancellationToken)
    {
        const string helpMessage = """
            **Available commands**

            /start - Start the bot and register your farm
            /farm - View your registered farm
            /changefarm - Register a different farm
            /status - View your registration status
            /resources - Configure resource notifications
            /help - Display this message
            /id - Display your Telegram ID
            """;

        await SendMessageAsync(
            chatId,
            helpMessage,
            cancellationToken
        );
    }

    // =========================================================
    // TELEGRAM MESSAGE HELPER
    // =========================================================

    private async Task SendMessageAsync(
        long chatId,
        string message,
        CancellationToken cancellationToken,
        InlineKeyboardMarkup? replyMarkup = null)
    {
        await _bot.SendMessage(
            chatId: chatId,
            text: message,
            parseMode: ParseMode.Markdown,
            replyMarkup: replyMarkup,
            cancellationToken: cancellationToken
        );
    }
}
