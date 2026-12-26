# Sunflower Notifier

A .NET Telegram bot that monitors Sunflower Land farms and sends notifications when resources are ready to collect.

## Features

- Monitor multiple farms, each linked to a Telegram user.
- Automatically detect resources becoming ready.
- Send grouped notifications to avoid message spam.
- Customize notification categories using `/resources`.
- Retry failed notifications.
- Store farm data, preferences, and notification events in SQLite.

## Commands

| Command | Description |
|---|---|
| `/start` | Register with the bot |
| `/id` | Get your Telegram user ID |
| `/farm` | Link a farm |
| `/changefarm` | Change your linked farm |
| `/status` | Check monitoring status |
| `/resources` | Manage notification preferences |
| `/help` | Show available commands |

## Technologies

- C# / .NET
- Telegram.Bot
- SQLite
- Sunflower Land API

## Configuration

Configure the following settings in `appsettings.json`:

- `Telegram:BotToken`
- `SunflowerApi:ApiKey`
- `PollSeconds`

**Note:** Keep API keys and bot tokens private. Do not commit secrets to version control.

## Getting Started

1. Clone the repository.
2. Configure your API keys and settings.
3. Restore NuGet packages.
4. Run the application:

```bash
dotnet restore
dotnet run
```

The bot will start polling registered farms and notifying users when their selected resources are ready.
