
using SunflowerNotifier.Data;
using SunflowerNotifier.Services;
using SunflowerNotifier.Telegram;
using SunflowerNotifier.Workers;
using Telegram.Bot;

var builder = Host.CreateApplicationBuilder(args);

// Validate Telegram configuration.
var botToken = builder.Configuration["Telegram:BotToken"];

if (string.IsNullOrWhiteSpace(botToken))
{
    throw new InvalidOperationException(
        "Telegram bot token is missing.");
}

// Sunflower API
builder.Services.AddHttpClient<FarmApiClient>();

// Telegram
builder.Services.AddSingleton<ITelegramBotClient>(
    new TelegramBotClient(botToken));

builder.Services.AddSingleton<TelegramAccessService>();

// Application services
builder.Services.AddSingleton<FarmResourceParser>();
builder.Services.AddSingleton<FarmEventRepository>();
builder.Services.AddSingleton<TelegramUserRepository>();
builder.Services.AddSingleton<ResourcePreferenceRepository>();

// Background workers
builder.Services.AddHostedService<FarmPollingWorker>();
builder.Services.AddHostedService<TelegramBotWorker>();
builder.Services.AddHostedService<NotificationDispatcher>();

var host = builder.Build();

// Initialize database repositories before workers start.
await host.Services
    .GetRequiredService<TelegramUserRepository>()
    .InitializeAsync();

await host.Services
    .GetRequiredService<FarmEventRepository>()
    .InitializeAsync();

await host.Services
    .GetRequiredService<ResourcePreferenceRepository>()
    .InitializeAsync();

await host.RunAsync();
