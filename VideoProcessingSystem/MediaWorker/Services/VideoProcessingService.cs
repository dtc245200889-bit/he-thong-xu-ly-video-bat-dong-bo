using System.Text.Json;
using Messaging.Contracts;
using MediaWorker.Models;
using Microsoft.Data.Sqlite;

namespace MediaWorker.Services;

public sealed class VideoProcessingService
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LeaseRenewalInterval = TimeSpan.FromSeconds(30);
    private readonly string _connectionString;
    private readonly string _outputDirectory;
    private readonly ILogger<VideoProcessingService> _logger;
    private readonly JobStatusNotifier _statusNotifier;

    public VideoProcessingService(
        IConfiguration configuration,
        IHostEnvironment environment,
        JobStatusNotifier statusNotifier,
        ILogger<VideoProcessingService> logger)
    {
        var storageRoot = Path.GetFullPath(
            configuration["Storage:RootPath"] ?? "../storage",
            environment.ContentRootPath);
        var databasePath = Path.Combine(storageRoot, "media.db");

        if (!File.Exists(databasePath))
        {
            throw new FileNotFoundException(
                "SQLite database was not found. Start MediaApi once to initialize it.",
                databasePath);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true
        }.ToString();
        _outputDirectory = Path.Combine(storageRoot, "outputs");
        _logger = logger;
        _statusNotifier = statusNotifier;

        Directory.CreateDirectory(_outputDirectory);
    }

    public async Task<ProcessingResult> ProcessAsync(
        VideoJobMessage message,
        CancellationToken cancellationToken)
    {
        var leaseOwner = Guid.NewGuid().ToString("N");
        var claim = await TryClaimJobAsync(message.JobId, leaseOwner, cancellationToken);
        if (claim.Status == ClaimStatus.Missing)
        {
            _logger.LogWarning("Job {JobId} was not found; moving message to the DLQ", message.JobId);
            return new ProcessingResult(ProcessingDisposition.PermanentFailure);
        }

        if (claim.Status is ClaimStatus.Terminal or ClaimStatus.Busy)
        {
            _logger.LogInformation(
                "Ignoring duplicate delivery for job {JobId} in state {ClaimStatus}",
                message.JobId,
                claim.Status);
            return claim.Status == ClaimStatus.Busy
                ? new ProcessingResult(
                    ProcessingDisposition.Busy,
                    GetBusyRetryDelay(claim.LeaseUntilUtc))
                : new ProcessingResult(ProcessingDisposition.Ignored);
        }

        var jobContext = claim.Context!;
        using var processingCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeatTask = RenewLeaseAsync(
            message.JobId,
            leaseOwner,
            processingCancellation,
            cancellationToken);

        try
        {
            var validationError = ValidateMessage(message, jobContext);
            if (validationError is not null)
            {
                await MarkFailedWithLeaseAsync(
                    message.JobId,
                    jobContext.VideoId,
                    leaseOwner,
                    validationError,
                    cancellationToken);
                return new ProcessingResult(ProcessingDisposition.PermanentFailure);
            }

            var token = processingCancellation.Token;
            await NotifyProgressAsync(message, leaseOwner, 10, token);
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            await NotifyProgressAsync(message, leaseOwner, 35, token);
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            await NotifyProgressAsync(message, leaseOwner, 70, token);

            var outputPath = Path.Combine(_outputDirectory, $"{message.JobId:N}.json");
            var metadata = new
            {
                simulationOnly = true,
                taskType = message.TaskType,
                sourceFileName = jobContext.FileName,
                sourceFileSizeBytes = new FileInfo(jobContext.StoragePath!).Length,
                note = "Simulated processing only; no video transcoding was performed.",
                completedAtUtc = DateTime.UtcNow
            };
            var metadataJson = JsonSerializer.Serialize(
                metadata,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    WriteIndented = true
                });

            await File.WriteAllTextAsync(outputPath, metadataJson, token);
            await SaveResultAsync(
                message.JobId,
                message.VideoId,
                leaseOwner,
                outputPath,
                metadataJson,
                token);

            _logger.LogInformation("Job {JobId} completed at {OutputPath}", message.JobId, outputPath);
            return new ProcessingResult(ProcessingDisposition.Processed);
        }
        finally
        {
            processingCancellation.Cancel();
            try
            {
                await heartbeatTask;
            }
            catch (OperationCanceledException) when (processingCancellation.IsCancellationRequested)
            {
            }

            await ReleaseLeaseAsync(message.JobId, leaseOwner);
        }
    }

    public async Task MarkRetryExhaustedAsync(
        Guid jobId,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        Guid? videoId = null;
        await using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = transaction;
            lookup.CommandText = "SELECT VideoId FROM Jobs WHERE Id = $jobId;";
            lookup.Parameters.AddWithValue("$jobId", jobId);
            var result = await lookup.ExecuteScalarAsync(cancellationToken);
            if (result is not null && result is not DBNull)
            {
                videoId = Guid.Parse(result.ToString()!);
            }
        }

        if (videoId is null)
        {
            transaction.Commit();
            return;
        }

        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE Jobs
            SET Status = 'Failed',
                CompletedAtUtc = $completedAt,
                ErrorMessage = $errorMessage
            WHERE Id = $jobId
              AND Status NOT IN ('Completed', 'Failed')
              AND NOT EXISTS (
                  SELECT 1 FROM JobProcessingLeases
                  WHERE JobId = $jobId AND LeaseUntilUtc > $now
              );
            """;
        update.Parameters.AddWithValue("$jobId", jobId);
        update.Parameters.AddWithValue("$completedAt", DateTime.UtcNow);
        update.Parameters.AddWithValue("$errorMessage", TruncateError(errorMessage));
        update.Parameters.AddWithValue("$now", DateTime.UtcNow);
        var changed = await update.ExecuteNonQueryAsync(cancellationToken);
        transaction.Commit();

        if (changed > 0)
        {
            await NotifyStatusBestEffortAsync(
                new JobStatusNotification(
                    jobId,
                    videoId.Value,
                    "Failed",
                    0,
                    errorMessage,
                    DateTime.UtcNow),
                cancellationToken);
        }
    }

    private async Task<ClaimResult> TryClaimJobAsync(
        Guid jobId,
        string leaseOwner,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);

        JobContext? context;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT Jobs.VideoId, Jobs.TaskType, Jobs.Status,
                       Videos.FileName, Videos.StoragePath
                FROM Jobs
                LEFT JOIN Videos ON Videos.Id = Jobs.VideoId
                WHERE Jobs.Id = $jobId;
                """;
            command.Parameters.AddWithValue("$jobId", jobId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                transaction.Commit();
                return new ClaimResult(ClaimStatus.Missing, null, null);
            }

            context = new JobContext(
                Guid.Parse(reader.GetString(0)),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4));
        }

        if (context.Status is "Completed" or "Failed")
        {
            transaction.Commit();
            return new ClaimResult(ClaimStatus.Terminal, context, null);
        }

        var now = DateTime.UtcNow;
        await using (var claim = connection.CreateCommand())
        {
            claim.Transaction = transaction;
            claim.CommandText = """
                INSERT INTO JobProcessingLeases (JobId, LeaseOwner, LeaseUntilUtc)
                VALUES ($jobId, $leaseOwner, $leaseUntil)
                ON CONFLICT(JobId) DO UPDATE SET
                    LeaseOwner = excluded.LeaseOwner,
                    LeaseUntilUtc = excluded.LeaseUntilUtc
                WHERE JobProcessingLeases.LeaseUntilUtc <= $now;
                """;
            claim.Parameters.AddWithValue("$jobId", jobId);
            claim.Parameters.AddWithValue("$leaseOwner", leaseOwner);
            claim.Parameters.AddWithValue("$leaseUntil", now.Add(LeaseDuration));
            claim.Parameters.AddWithValue("$now", now);
            if (await claim.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                DateTime? leaseUntil;
                await using (var readLease = connection.CreateCommand())
                {
                    readLease.Transaction = transaction;
                    readLease.CommandText =
                        "SELECT LeaseUntilUtc FROM JobProcessingLeases WHERE JobId = $jobId;";
                    readLease.Parameters.AddWithValue("$jobId", jobId);
                    var value = await readLease.ExecuteScalarAsync(cancellationToken);
                    leaseUntil = value is null || value is DBNull
                        ? null
                        : Convert.ToDateTime(value, System.Globalization.CultureInfo.InvariantCulture);
                }

                transaction.Commit();
                return new ClaimResult(ClaimStatus.Busy, context, leaseUntil);
            }
        }

        await using (var markProcessing = connection.CreateCommand())
        {
            markProcessing.Transaction = transaction;
            markProcessing.CommandText = """
                UPDATE Jobs
                SET Status = 'Processing'
                WHERE Id = $jobId AND Status NOT IN ('Completed', 'Failed');
                """;
            markProcessing.Parameters.AddWithValue("$jobId", jobId);
            if (await markProcessing.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                await DeleteLeaseAsync(connection, transaction, jobId, leaseOwner, cancellationToken);
                transaction.Commit();
                return new ClaimResult(ClaimStatus.Terminal, context, null);
            }
        }

        transaction.Commit();
        await NotifyStatusBestEffortAsync(
            new JobStatusNotification(
                jobId,
                context.VideoId,
                "Processing",
                0,
                "Worker đã nhận Job để xử lý.",
                DateTime.UtcNow),
            cancellationToken);
        return new ClaimResult(ClaimStatus.Claimed, context, null);
    }

    private static TimeSpan GetBusyRetryDelay(DateTime? leaseUntilUtc)
    {
        if (leaseUntilUtc is null)
        {
            return TimeSpan.FromSeconds(5);
        }

        var remaining = leaseUntilUtc.Value - DateTime.UtcNow;
        return remaining < TimeSpan.FromSeconds(5)
            ? TimeSpan.FromSeconds(5)
            : remaining;
    }

    private static string? ValidateMessage(VideoJobMessage message, JobContext context)
    {
        if (context.VideoId != message.VideoId)
        {
            return "The message video ID does not match the database job.";
        }

        if (context.StoragePath is null || !File.Exists(context.StoragePath))
        {
            return "The uploaded video file is missing.";
        }

        if (!string.Equals(
            message.TaskType,
            "SimulatedTranscode",
            StringComparison.Ordinal))
        {
            return $"Unsupported task type: {message.TaskType}.";
        }

        return null;
    }

    private async Task NotifyProgressAsync(
        VideoJobMessage message,
        string leaseOwner,
        int progress,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Jobs
            SET Status = 'Processing', Progress = $progress
            WHERE Id = $jobId
              AND Status = 'Processing'
              AND EXISTS (
                  SELECT 1 FROM JobProcessingLeases
                  WHERE JobId = $jobId AND LeaseOwner = $leaseOwner
              );
            """;
        command.Parameters.AddWithValue("$jobId", message.JobId);
        command.Parameters.AddWithValue("$leaseOwner", leaseOwner);
        command.Parameters.AddWithValue("$progress", progress);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException($"Worker lost the processing lease for job {message.JobId}.");
        }

        _logger.LogInformation("Job {JobId} progress: {Progress}%", message.JobId, progress);
        await NotifyStatusBestEffortAsync(
            new JobStatusNotification(
                message.JobId,
                message.VideoId,
                "Processing",
                progress,
                $"Đang xử lý video ({progress}%).",
                DateTime.UtcNow),
            cancellationToken);
    }

    private async Task MarkFailedWithLeaseAsync(
        Guid jobId,
        Guid videoId,
        string leaseOwner,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE Jobs
            SET Status = 'Failed',
                CompletedAtUtc = $completedAt,
                ErrorMessage = $errorMessage
            WHERE Id = $jobId
              AND Status = 'Processing'
              AND EXISTS (
                  SELECT 1 FROM JobProcessingLeases
                  WHERE JobId = $jobId AND LeaseOwner = $leaseOwner
              );
            """;
        command.Parameters.AddWithValue("$jobId", jobId);
        command.Parameters.AddWithValue("$leaseOwner", leaseOwner);
        command.Parameters.AddWithValue("$completedAt", DateTime.UtcNow);
        command.Parameters.AddWithValue("$errorMessage", TruncateError(errorMessage));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException($"Worker lost the processing lease for job {jobId}.");
        }

        await DeleteLeaseAsync(connection, transaction, jobId, leaseOwner, cancellationToken);
        transaction.Commit();
        await NotifyStatusBestEffortAsync(
            new JobStatusNotification(
                jobId,
                videoId,
                "Failed",
                0,
                errorMessage,
                DateTime.UtcNow),
            cancellationToken);
    }

    private async Task SaveResultAsync(
        Guid jobId,
        Guid videoId,
        string leaseOwner,
        string outputPath,
        string metadataJson,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);

        await using (var resultCommand = connection.CreateCommand())
        {
            resultCommand.Transaction = transaction;
            resultCommand.CommandText = """
                INSERT INTO JobResults (Id, JobId, OutputFilePath, MetadataJson, CreatedAtUtc)
                VALUES ($id, $jobId, $outputPath, $metadataJson, $createdAt)
                ON CONFLICT(JobId) DO UPDATE SET
                    OutputFilePath = excluded.OutputFilePath,
                    MetadataJson = excluded.MetadataJson,
                    CreatedAtUtc = excluded.CreatedAtUtc;
                """;
            resultCommand.Parameters.AddWithValue("$id", Guid.NewGuid());
            resultCommand.Parameters.AddWithValue("$jobId", jobId);
            resultCommand.Parameters.AddWithValue("$outputPath", outputPath);
            resultCommand.Parameters.AddWithValue("$metadataJson", metadataJson);
            resultCommand.Parameters.AddWithValue("$createdAt", DateTime.UtcNow);
            await resultCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var jobCommand = connection.CreateCommand())
        {
            jobCommand.Transaction = transaction;
            jobCommand.CommandText = """
                UPDATE Jobs
                SET Status = 'Completed',
                    Progress = 100,
                    CompletedAtUtc = $completedAt,
                    ErrorMessage = NULL
                WHERE Id = $jobId
                  AND Status = 'Processing'
                  AND EXISTS (
                      SELECT 1 FROM JobProcessingLeases
                      WHERE JobId = $jobId AND LeaseOwner = $leaseOwner
                  );
                """;
            jobCommand.Parameters.AddWithValue("$jobId", jobId);
            jobCommand.Parameters.AddWithValue("$leaseOwner", leaseOwner);
            jobCommand.Parameters.AddWithValue("$completedAt", DateTime.UtcNow);
            if (await jobCommand.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException($"Worker lost the processing lease for job {jobId}.");
            }
        }

        await DeleteLeaseAsync(connection, transaction, jobId, leaseOwner, cancellationToken);
        transaction.Commit();
        await NotifyStatusBestEffortAsync(
            new JobStatusNotification(
                jobId,
                videoId,
                "Completed",
                100,
                "Xử lý video đã hoàn tất.",
                DateTime.UtcNow),
            cancellationToken);
    }

    private async Task RenewLeaseAsync(
        Guid jobId,
        string leaseOwner,
        CancellationTokenSource processingCancellation,
        CancellationToken applicationCancellation)
    {
        try
        {
            while (!processingCancellation.IsCancellationRequested)
            {
                await Task.Delay(LeaseRenewalInterval, processingCancellation.Token);
                await using var connection = await OpenConnectionAsync(processingCancellation.Token);
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    UPDATE JobProcessingLeases
                    SET LeaseUntilUtc = $leaseUntil
                    WHERE JobId = $jobId AND LeaseOwner = $leaseOwner;
                    """;
                command.Parameters.AddWithValue("$jobId", jobId);
                command.Parameters.AddWithValue("$leaseOwner", leaseOwner);
                command.Parameters.AddWithValue("$leaseUntil", DateTime.UtcNow.Add(LeaseDuration));
                if (await command.ExecuteNonQueryAsync(processingCancellation.Token) != 1)
                {
                    _logger.LogError("Worker lost the processing lease for job {JobId}", jobId);
                    processingCancellation.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (processingCancellation.IsCancellationRequested)
        {
        }
        catch (SqliteException exception) when (!applicationCancellation.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Could not renew processing lease for job {JobId}", jobId);
            processingCancellation.Cancel();
        }
    }

    private async Task ReleaseLeaseAsync(Guid jobId, string leaseOwner)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(CancellationToken.None);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM JobProcessingLeases
                WHERE JobId = $jobId AND LeaseOwner = $leaseOwner;
                """;
            command.Parameters.AddWithValue("$jobId", jobId);
            command.Parameters.AddWithValue("$leaseOwner", leaseOwner);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (SqliteException exception)
        {
            _logger.LogError(exception, "Could not release processing lease for job {JobId}", jobId);
        }
    }

    private static async Task DeleteLeaseAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid jobId,
        string leaseOwner,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM JobProcessingLeases
            WHERE JobId = $jobId AND LeaseOwner = $leaseOwner;
            """;
        command.Parameters.AddWithValue("$jobId", jobId);
        command.Parameters.AddWithValue("$leaseOwner", leaseOwner);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private async Task NotifyStatusBestEffortAsync(
        JobStatusNotification notification,
        CancellationToken cancellationToken)
    {
        try
        {
            await _statusNotifier.NotifyAsync(notification, cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Could not publish status notification for job {JobId}",
                notification.JobId);
        }
    }

    private static string TruncateError(string errorMessage) =>
        errorMessage.Length <= 2000 ? errorMessage : errorMessage[..2000];

    private enum ClaimStatus
    {
        Missing,
        Terminal,
        Busy,
        Claimed
    }

    private sealed record ClaimResult(
        ClaimStatus Status,
        JobContext? Context,
        DateTime? LeaseUntilUtc);

    private sealed record JobContext(
        Guid VideoId,
        string TaskType,
        string Status,
        string? FileName,
        string? StoragePath);
}

public enum ProcessingDisposition
{
    Processed,
    Ignored,
    Busy,
    PermanentFailure
}

public sealed record ProcessingResult(
    ProcessingDisposition Disposition,
    TimeSpan? RetryDelay = null);
