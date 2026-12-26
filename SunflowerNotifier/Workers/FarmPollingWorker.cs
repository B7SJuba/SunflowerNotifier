
using SunflowerNotifier.Data;
using SunflowerNotifier.Services;

namespace SunflowerNotifier.Workers;

public class FarmPollingWorker : BackgroundService
{
    private readonly FarmApiClient _farmApiClient;
    private readonly FarmResourceParser _parser;
    private readonly FarmEventRepository _repository;
    private readonly TelegramUserRepository _userRepository;
    private readonly ILogger<FarmPollingWorker> _logger;
    private readonly int _pollSeconds;

    private int _consecutiveRateLimits;
    private DateTimeOffset _lastApiRequestAt = DateTimeOffset.MinValue;


    // Each farm has its own last-seen updatedAt value.
    private readonly Dictionary<string, string> _lastUpdatedAt =
        new(StringComparer.OrdinalIgnoreCase);

    public FarmPollingWorker(
        FarmApiClient farmApiClient,
        FarmResourceParser parser,
        FarmEventRepository repository,
        TelegramUserRepository userRepository,
        IConfiguration configuration,
        ILogger<FarmPollingWorker> logger)
    {
        _farmApiClient = farmApiClient;
        _parser = parser;
        _repository = repository;
        _userRepository = userRepository;
        _logger = logger;

        _pollSeconds = Math.Max(
            5,
            configuration.GetValue<int>("PollSeconds", 20)
        );
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Multi-farm polling worker started. Interval: {PollSeconds}s",
            _pollSeconds
        );

        await _repository.InitializeAsync();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollAllFarmsAsync(stoppingToken);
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
                    "Unexpected error in multi-farm polling cycle."
                );
            }

            try
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(_pollSeconds),
                    stoppingToken
                );
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        _logger.LogInformation("Multi-farm polling worker stopped.");
    }


    private async Task PollAllFarmsAsync(
        CancellationToken cancellationToken)
    {
        var assignments =
            await _userRepository.GetActiveFarmAssignmentsAsync(
                cancellationToken
            );

        var farmIds = assignments
            .Where(user => !string.IsNullOrWhiteSpace(user.FarmId))
            .Select(user => user.FarmId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        _logger.LogInformation(
            "Found {UserCount} registered users and {FarmCount} unique farms.",
            assignments.Count,
            farmIds.Count
        );

        for (int i = 0; i < farmIds.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string farmId = farmIds[i];

            await PollFarmAsync(farmId, cancellationToken);

            // Wait 10 seconds between farm requests.
            if (i < farmIds.Count - 1)
            {
                _logger.LogInformation(
                    "Waiting 10 seconds before polling the next farm."
                );

                await Task.Delay(
                    TimeSpan.FromSeconds(10),
                    cancellationToken
                );
            }
        }

        // Process due events on every cycle.
        var queuedCount =
            await _repository.QueueDueEventsAsync();

        if (queuedCount > 0)
        {
            _logger.LogInformation(
                "Queued {Count} farm events for notification.",
                queuedCount
            );
        }
    }


    private async Task PollFarmAsync(
        string farmId,
        CancellationToken cancellationToken)
    {


        try
        {

            _logger.LogDebug("Polling farm {FarmId}.", farmId);

            var snapshot = await _farmApiClient.GetFarmAsync(
                farmId,
                cancellationToken
            );

            // A successful request resets the rate-limit backoff.
            _consecutiveRateLimits = 0;

            if (_lastUpdatedAt.TryGetValue(
                    farmId,
                    out var previousUpdatedAt)
                && previousUpdatedAt == snapshot.UpdatedAt)
            {
                _logger.LogDebug(
                    "Farm {FarmId} has not changed.",
                    farmId
                );

                return;
            }

            _logger.LogInformation(
                "Farm {FarmId} updatedAt changed: {UpdatedAt}",
                farmId,
                snapshot.UpdatedAt
            );

            var resources = _parser.Parse(snapshot.Farm);

            var farmResources = resources
                .Select(resource => resource with
                {
                    EventKey = $"{farmId}:{resource.EventKey}"
                })
                .ToList();

            await _repository.ReconcileAsync(
                farmId,
                farmResources
            );

            _lastUpdatedAt[farmId] = snapshot.UpdatedAt;

            _logger.LogInformation(
                "Farm {FarmId}: reconciled {ResourceCount} resources.",
                farmId,
                farmResources.Count
            );
        }
        catch (SunflowerApiRateLimitException ex)
        {
            _consecutiveRateLimits++;

            // Exponential backoff: 1, 2, 4, 8, 15 minutes.
            var backoffMinutes = Math.Min(
                Math.Pow(2, _consecutiveRateLimits - 1),
                15
            );

            var delay = ex.RetryAfter ?? TimeSpan.FromMinutes(backoffMinutes);

            // Never retry more aggressively than a 5-second minimum.
            delay = TimeSpan.FromSeconds(
                Math.Max(5, delay.TotalSeconds)
            );

            _logger.LogWarning(
                "Sunflower API rate limit reached. Pausing all farm requests for {Delay}.",
                delay
            );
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
                "Failed to process farm {FarmId}. It will be retried next cycle.",
                farmId
            );
        }
    }

}
