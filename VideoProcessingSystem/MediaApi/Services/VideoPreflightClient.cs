using Grpc.Core;
using VideoProcessing.Grpc;

namespace MediaApi.Services;

public sealed class VideoPreflightClient(
    VideoPreflightService.VideoPreflightServiceClient client,
    IConfiguration configuration,
    ILogger<VideoPreflightClient> logger)
{
    private readonly int _deadlineSeconds = Math.Max(
        1,
        configuration.GetValue("GrpcService:DeadlineSeconds", 5));

    public async Task<InspectVideoResponse> InspectAsync(
        Guid videoId,
        string fileExtension,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.InspectVideoAsync(
                new InspectVideoRequest
                {
                    VideoId = videoId.ToString(),
                    FileExtension = fileExtension
                },
                deadline: DateTime.UtcNow.AddSeconds(_deadlineSeconds),
                cancellationToken: cancellationToken).ResponseAsync;
        }
        catch (RpcException exception)
            when (exception.StatusCode == StatusCode.Cancelled
                  && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "Video preflight was cancelled with the HTTP request.",
                exception,
                cancellationToken);
        }
        catch (RpcException exception)
        {
            logger.LogWarning(
                exception,
                "Video preflight RPC failed for video {VideoId} with {StatusCode}",
                videoId,
                exception.StatusCode);
            throw new VideoPreflightRpcException(exception.StatusCode, exception);
        }
    }
}

public sealed class VideoPreflightRpcException(
    StatusCode statusCode,
    RpcException innerException)
    : Exception("The video preflight service call failed.", innerException)
{
    public StatusCode StatusCode { get; } = statusCode;
}

public sealed class VideoPreflightRejectedException(string message)
    : Exception(message);
