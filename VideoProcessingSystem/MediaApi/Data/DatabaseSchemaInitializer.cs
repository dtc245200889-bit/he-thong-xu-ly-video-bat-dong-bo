using Microsoft.EntityFrameworkCore;

namespace MediaApi.Data;

public static class DatabaseSchemaInitializer
{
    public static async Task InitializeAsync(
        AppDbContext database,
        CancellationToken cancellationToken = default)
    {
        await database.Database.EnsureCreatedAsync(cancellationToken);

        await database.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "OutboxMessages" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_OutboxMessages" PRIMARY KEY,
                "Type" TEXT NOT NULL,
                "Payload" TEXT NOT NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                "NextAttemptAtUtc" TEXT NOT NULL,
                "Attempts" INTEGER NOT NULL,
                "SentAtUtc" TEXT NULL,
                "LeaseOwner" TEXT NULL,
                "LeaseUntilUtc" TEXT NULL,
                "LastError" TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_OutboxMessages_SentAtUtc_NextAttemptAtUtc_LeaseUntilUtc"
                ON "OutboxMessages" ("SentAtUtc", "NextAttemptAtUtc", "LeaseUntilUtc");
            CREATE TABLE IF NOT EXISTS "JobProcessingLeases" (
                "JobId" TEXT NOT NULL CONSTRAINT "PK_JobProcessingLeases" PRIMARY KEY,
                "LeaseOwner" TEXT NOT NULL,
                "LeaseUntilUtc" TEXT NOT NULL,
                CONSTRAINT "FK_JobProcessingLeases_Jobs_JobId"
                    FOREIGN KEY ("JobId") REFERENCES "Jobs" ("Id") ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS "IX_JobProcessingLeases_LeaseUntilUtc"
                ON "JobProcessingLeases" ("LeaseUntilUtc");
            """,
            cancellationToken);
    }
}
