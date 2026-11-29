namespace MediaWorker.Models;

public sealed record JobStatusNotification(
    Guid JobId,
    Guid VideoId,
    string Status,
    int Progress,
    string? Message,
    DateTime UpdatedAt);
