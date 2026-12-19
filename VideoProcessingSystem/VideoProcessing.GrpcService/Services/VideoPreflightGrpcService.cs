using Grpc.Core;
using VideoProcessing.Grpc;

namespace VideoProcessing.GrpcService;

public sealed class VideoPreflightGrpcService(
    VideoPreflightInspector inspector,
    ILogger<VideoPreflightGrpcService> logger)
    : VideoPreflightService.VideoPreflightServiceBase
{
    public override async Task<InspectVideoResponse> InspectVideo(
        InspectVideoRequest request,
        ServerCallContext context)
    {
        if (!Guid.TryParse(request.VideoId, out var videoId) || videoId == Guid.Empty)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "Video ID không hợp lệ."));
        }

        if (string.IsNullOrWhiteSpace(request.FileExtension))
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "Phần mở rộng file là bắt buộc."));
        }

        var result = await inspector.InspectAsync(
            videoId,
            request.FileExtension,
            context.CancellationToken);

        logger.LogInformation(
            "Video preflight {VideoId}: ready={CanBeProcessed}, size={FileSizeBytes}",
            videoId,
            result.CanBeProcessed,
            result.FileSizeBytes);

        return new InspectVideoResponse
        {
            CanBeProcessed = result.CanBeProcessed,
            FileSizeBytes = result.FileSizeBytes,
            FileExtension = result.FileExtension,
            Message = result.Message
        };
    }
}
