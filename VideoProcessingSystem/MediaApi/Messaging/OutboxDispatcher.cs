using System.Text.Json;
using Messaging.Contracts;
using MediaApi.Data;
using MediaApi.Models;
using Microsoft.EntityFrameworkCore;

namespace MediaApi.Messaging;

public sealed class OutboxDispatcher(
    IServiceScopeFactory scopeFactory,
    RabbitMqPublisher publisher,
    ILogger<OutboxDispatcher> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Outbox dispatcher is starting");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var message = await ClaimNextAsync(stoppingToken);
                if (message is null)
                {
                    await Task.Delay(PollInterval, stoppingToken);
                    continue;
                }

                await DispatchAsync(message, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Outbox dispatcher iteration failed");
                await Task.Delay(PollInterval, stoppingToken);
            }
        }

        logger.LogInformation("Outbox dispatcher is stopping");
    }

    private async Task<OutboxMessage?> ClaimNextAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var owner = Guid.NewGuid().ToString("N");
        var leaseUntil = now.Add(LeaseDuration);

        var affected = await database.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "OutboxMessages"
            SET "LeaseOwner" = {owner}, "LeaseUntilUtc" = {leaseUntil}
            WHERE "Id" = (
                SELECT "Id"
                FROM "OutboxMessages"
                WHERE "SentAtUtc" IS NULL
                  AND "NextAttemptAtUtc" <= {now}
                  AND ("LeaseUntilUtc" IS NULL OR "LeaseUntilUtc" <= {now})
                ORDER BY "CreatedAtUtc"
                LIMIT 1
            )
              AND "SentAtUtc" IS NULL
              AND ("LeaseUntilUtc" IS NULL OR "LeaseUntilUtc" <= {now});
            """,
            cancellationToken);

        if (affected == 0)
        {
            return null;
        }

        return await database.OutboxMessages
            .AsNoTracking()
            .SingleAsync(message => message.LeaseOwner == owner, cancellationToken);
    }

    private async Task DispatchAsync(
        OutboxMessage outboxMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (outboxMessage.Type != typeof(VideoJobMessage).FullName)
            {
                throw new InvalidDataException(
                    $"Unsupported outbox message type: {outboxMessage.Type}.");
            }

            var message = JsonSerializer.Deserialize<VideoJobMessage>(outboxMessage.Payload)
                ?? throw new JsonException("Outbox payload was empty.");

            publisher.Publish(message);
            await MarkSentAsync(outboxMessage.Id, outboxMessage.LeaseOwner!, cancellationToken);
            logger.LogInformation(
                "Published outbox message {OutboxMessageId} for job {JobId}",
                outboxMessage.Id,
                message.JobId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await ReleaseLeaseAsync(outboxMessage.Id, outboxMessage.LeaseOwner!);
            throw;
        }
        catch (Exception exception)
        {
            await ScheduleRetryAsync(
                outboxMessage.Id,
                outboxMessage.LeaseOwner!,
                outboxMessage.Attempts,
                exception,
                cancellationToken);
        }
    }

    private async Task MarkSentAsync(
        Guid id,
        string leaseOwner,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var message = await database.OutboxMessages
            .SingleOrDefaultAsync(
                item => item.Id == id && item.LeaseOwner == leaseOwner,
                cancellationToken);

        if (message is null)
        {
            logger.LogWarning(
                "Outbox lease expired before marking message {OutboxMessageId} sent",
                id);
            return;
        }

        message.SentAtUtc = DateTime.UtcNow;
        message.LeaseOwner = null;
        message.LeaseUntilUtc = null;
        message.LastError = null;
        await database.SaveChangesAsync(cancellationToken);
    }

    private async Task ScheduleRetryAsync(
        Guid id,
        string leaseOwner,
        int previousAttempts,
        Exception exception,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var message = await database.OutboxMessages
            .SingleOrDefaultAsync(
                item => item.Id == id && item.LeaseOwner == leaseOwner,
                cancellationToken);

        if (message is null)
        {
            logger.LogWarning(
                exception,
                "Outbox lease expired while publishing message {OutboxMessageId}",
                id);
            return;
        }

        var attempts = previousAttempts + 1;
        var delaySeconds = Math.Min(30, Math.Pow(2, Math.Min(attempts - 1, 5)));
        message.Attempts = attempts;
        message.NextAttemptAtUtc = DateTime.UtcNow.AddSeconds(delaySeconds);
        message.LeaseOwner = null;
        message.LeaseUntilUtc = null;
        message.LastError = exception.Message.Length <= 2000
            ? exception.Message
            : exception.Message[..2000];
        await database.SaveChangesAsync(cancellationToken);

        logger.LogWarning(
            exception,
            "Could not publish outbox message {OutboxMessageId}; retry {Attempt} scheduled in {DelaySeconds}s",
            id,
            attempts,
            delaySeconds);
    }

    private async Task ReleaseLeaseAsync(Guid id, string leaseOwner)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await database.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "OutboxMessages"
                SET "LeaseOwner" = NULL, "LeaseUntilUtc" = NULL
                WHERE "Id" = {id} AND "LeaseOwner" = {leaseOwner} AND "SentAtUtc" IS NULL;
                """);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Could not release outbox lease {OutboxMessageId}", id);
        }
    }
}
