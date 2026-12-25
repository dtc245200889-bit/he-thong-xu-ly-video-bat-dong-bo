namespace Messaging.Contracts;

public sealed record VideoJobMessage(Guid JobId, Guid VideoId, string TaskType);

public static class VideoJobQueues
{
    public const string Main = "video-processing";
    public const string Retry = "video-processing.retry";
    public const string RetryExchange = "video-processing.retry.exchange";
    public const string DeadLetter = "video-processing.dead-letter";
    public const string DeadLetterExchange = "video-processing.dead-letter.exchange";
    public const string RetryCountHeader = "x-app-retry-count";
    public const int MaximumRetries = 5;
}
