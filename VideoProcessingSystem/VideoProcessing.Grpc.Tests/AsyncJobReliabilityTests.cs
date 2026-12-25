using Messaging.Contracts;
using MediaApi.Data;
using MediaWorker.Models;
using MediaWorker.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace VideoProcessing.Grpc.Tests;

public sealed class AsyncJobReliabilityTests
{
    [Fact]
    public async Task SchemaInitializerAddsOutboxTablesWithoutReplacingExistingData()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var databasePath = Path.Combine(root, "media.db");
            await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE Videos (
                        Id TEXT NOT NULL PRIMARY KEY,
                        FileName TEXT NOT NULL,
                        StoragePath TEXT NOT NULL,
                        CreatedAtUtc TEXT NOT NULL
                    );
                    INSERT INTO Videos (Id, FileName, StoragePath, CreatedAtUtc)
                    VALUES ('video-id', 'kept.mp4', 'kept.mp4', '2026-01-01 00:00:00');
                    """;
                await command.ExecuteNonQueryAsync();
            }

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={databasePath}")
                .Options;
            await using var database = new AppDbContext(options);
            await DatabaseSchemaInitializer.InitializeAsync(database);

            await using var verifyConnection = new SqliteConnection($"Data Source={databasePath}");
            await verifyConnection.OpenAsync();
            await using var verify = verifyConnection.CreateCommand();
            verify.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM Videos WHERE Id = 'video-id'),
                    (SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'OutboxMessages'),
                    (SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'JobProcessingLeases');
                """;
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal(1, reader.GetInt32(1));
            Assert.Equal(1, reader.GetInt32(2));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DuplicateConcurrentDeliveriesOnlyCompleteOneJob()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var uploads = Path.Combine(root, "uploads");
            Directory.CreateDirectory(uploads);
            Directory.CreateDirectory(Path.Combine(root, "outputs"));
            var jobId = Guid.NewGuid();
            var videoId = Guid.NewGuid();
            var videoPath = Path.Combine(uploads, $"{videoId:N}.mp4");
            await File.WriteAllTextAsync(videoPath, "test video");
            var databasePath = Path.Combine(root, "media.db");
            await CreateWorkerDatabaseAsync(databasePath, jobId, videoId, videoPath);

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:RootPath"] = root,
                    ["MediaApi:BaseUrl"] = "ftp://127.0.0.1/"
                })
                .Build();
            var notifier = new JobStatusNotifier(
                configuration,
                NullLogger<JobStatusNotifier>.Instance);
            var service = new VideoProcessingService(
                configuration,
                new TestHostEnvironment(root),
                notifier,
                NullLogger<VideoProcessingService>.Instance);
            var message = new VideoJobMessage(jobId, videoId, "SimulatedTranscode");

            var outcomes = await Task.WhenAll(
                service.ProcessAsync(message, CancellationToken.None),
                service.ProcessAsync(message, CancellationToken.None));

            Assert.Single(outcomes, outcome => outcome.Disposition == ProcessingDisposition.Processed);
            Assert.Single(outcomes, outcome => outcome.Disposition == ProcessingDisposition.Busy);

            await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT Jobs.Status, Jobs.Progress, COUNT(JobResults.Id)
                    FROM Jobs
                    LEFT JOIN JobResults ON JobResults.JobId = Jobs.Id
                    WHERE Jobs.Id = $jobId
                    GROUP BY Jobs.Id;
                    """;
                command.Parameters.AddWithValue("$jobId", jobId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("Completed", reader.GetString(0));
                Assert.Equal(100, reader.GetInt32(1));
                Assert.Equal(1, reader.GetInt32(2));
            }

            var duplicateOutcome = await service.ProcessAsync(message, CancellationToken.None);
            Assert.Equal(ProcessingDisposition.Ignored, duplicateOutcome.Disposition);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CreateWorkerDatabaseAsync(
        string databasePath,
        Guid jobId,
        Guid videoId,
        string videoPath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE Videos (
                Id TEXT NOT NULL PRIMARY KEY,
                FileName TEXT NOT NULL,
                StoragePath TEXT NOT NULL,
                CreatedAtUtc TEXT NOT NULL
            );
            CREATE TABLE Jobs (
                Id TEXT NOT NULL PRIMARY KEY,
                VideoId TEXT NOT NULL,
                TaskType TEXT NOT NULL,
                Status TEXT NOT NULL,
                Progress INTEGER NOT NULL,
                CreatedAtUtc TEXT NOT NULL,
                CompletedAtUtc TEXT NULL,
                ErrorMessage TEXT NULL
            );
            CREATE TABLE JobResults (
                Id TEXT NOT NULL PRIMARY KEY,
                JobId TEXT NOT NULL UNIQUE,
                OutputFilePath TEXT NOT NULL,
                MetadataJson TEXT NOT NULL,
                CreatedAtUtc TEXT NOT NULL
            );
            CREATE TABLE JobProcessingLeases (
                JobId TEXT NOT NULL PRIMARY KEY,
                LeaseOwner TEXT NOT NULL,
                LeaseUntilUtc TEXT NOT NULL
            );
            INSERT INTO Videos (Id, FileName, StoragePath, CreatedAtUtc)
            VALUES ($videoId, 'sample.mp4', $videoPath, $now);
            INSERT INTO Jobs (Id, VideoId, TaskType, Status, Progress, CreatedAtUtc)
            VALUES ($jobId, $videoId, 'SimulatedTranscode', 'Pending', 0, $now);
            """;
        command.Parameters.AddWithValue("$videoId", videoId);
        command.Parameters.AddWithValue("$jobId", jobId);
        command.Parameters.AddWithValue("$videoPath", videoPath);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow);
        await command.ExecuteNonQueryAsync();
    }

    private static string CreateTemporaryDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"video-processing-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "VideoProcessing.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
