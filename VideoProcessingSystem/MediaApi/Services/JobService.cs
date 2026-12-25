using System.Text.Json;
using MediaApi.Data;
using MediaApi.Models;
using Messaging.Contracts;
using Microsoft.EntityFrameworkCore;
using Path = System.IO.Path;

namespace MediaApi.Services;

public sealed class JobService(
    AppDbContext database,
    JobStatusNotifier statusNotifier,
    VideoPreflightClient videoPreflightClient,
    ILogger<JobService> logger)
{
    public const string SimulatedTranscodeTask = "SimulatedTranscode";

    public static bool IsSupportedTaskType(string? taskType) =>
        string.Equals(
            taskType?.Trim(),
            SimulatedTranscodeTask,
            StringComparison.OrdinalIgnoreCase);

    public async Task<Job?> CreateAsync(
        Guid videoId,
        CancellationToken cancellationToken)
    {
        var video = await database.Videos
            .FirstOrDefaultAsync(item => item.Id == videoId, cancellationToken);

        if (video is null)
        {
            return null;
        }

        var inspection = await videoPreflightClient.InspectAsync(
            video.Id,
            Path.GetExtension(video.StoragePath),
            cancellationToken);

        if (!inspection.CanBeProcessed)
        {
            throw new VideoPreflightRejectedException(inspection.Message);
        }

        var job = new Job
        {
            VideoId = videoId,
            TaskType = SimulatedTranscodeTask,
            Status = "Pending",
            Progress = 0
        };

        var message = new VideoJobMessage(job.Id, videoId, job.TaskType);
        var outboxMessage = new OutboxMessage
        {
            Type = typeof(VideoJobMessage).FullName!,
            Payload = JsonSerializer.Serialize(message)
        };

        await using (var transaction = await database.Database.BeginTransactionAsync(cancellationToken))
        {
            database.Jobs.Add(job);
            database.OutboxMessages.Add(outboxMessage);
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        try
        {
            await statusNotifier.NotifyAsync(new JobStatusNotification(
                job.Id,
                job.VideoId,
                job.Status,
                job.Progress,
                "Job đã được tạo và đang chờ xử lý.",
                DateTime.UtcNow));
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not publish initial status for job {JobId}", job.Id);
        }

        return job;
    }

    public Task<Job?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        return database.Jobs
            .Include(job => job.Result)
            .FirstOrDefaultAsync(job => job.Id == id, cancellationToken);
    }

    public async Task<IReadOnlyList<Job>> GetAllAsync(CancellationToken cancellationToken)
    {
        return await database.Jobs
            .Include(job => job.Result)
            .OrderByDescending(job => job.CreatedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task MarkFailedAsync(
        Guid id,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        var job = await database.Jobs.FirstOrDefaultAsync(
            item => item.Id == id,
            cancellationToken);

        if (job is null)
        {
            return;
        }

        job.Status = "Failed";
        job.CompletedAtUtc = DateTime.UtcNow;
        job.ErrorMessage = errorMessage;
        await database.SaveChangesAsync(cancellationToken);
        await statusNotifier.NotifyAsync(new JobStatusNotification(
            job.Id,
            job.VideoId,
            job.Status,
            job.Progress,
            errorMessage,
            DateTime.UtcNow));
    }
}
