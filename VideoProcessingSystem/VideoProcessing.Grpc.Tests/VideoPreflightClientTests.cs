using Grpc.Core;
using MediaApi.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using VideoProcessing.Grpc;
using Xunit;

namespace VideoProcessing.Grpc.Tests;

public sealed class VideoPreflightClientTests
{
    [Fact]
    public async Task InspectAsyncPassesDeadlineAndCancellationToken()
    {
        var client = new StubVideoPreflightClient(options =>
            CreateCall(Task.FromResult(new InspectVideoResponse
            {
                CanBeProcessed = true,
                FileSizeBytes = 17,
                FileExtension = ".mp4"
            })));
        var service = CreateService(client);
        using var cancellationSource = new CancellationTokenSource();

        var response = await service.InspectAsync(
            Guid.NewGuid(),
            ".mp4",
            cancellationSource.Token);

        Assert.True(response.CanBeProcessed);
        Assert.Equal(cancellationSource.Token, client.CapturedOptions.CancellationToken);
        Assert.NotNull(client.CapturedOptions.Deadline);
        Assert.InRange(
            client.CapturedOptions.Deadline!.Value,
            DateTime.UtcNow.AddSeconds(3),
            DateTime.UtcNow.AddSeconds(5));
    }

    [Theory]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.DeadlineExceeded)]
    public async Task InspectAsyncPreservesRpcStatusCode(StatusCode statusCode)
    {
        var client = new StubVideoPreflightClient(_ =>
            CreateCall(Task.FromException<InspectVideoResponse>(
                new RpcException(new Status(statusCode, "test")))));
        var service = CreateService(client);

        var exception = await Assert.ThrowsAsync<VideoPreflightRpcException>(
            () => service.InspectAsync(Guid.NewGuid(), ".mp4", CancellationToken.None));

        Assert.Equal(statusCode, exception.StatusCode);
    }

    [Fact]
    public async Task InspectAsyncTurnsRequestCancellationIntoOperationCanceledException()
    {
        var client = new StubVideoPreflightClient(_ =>
            CreateCall(Task.FromException<InspectVideoResponse>(
                new RpcException(new Status(StatusCode.Cancelled, "cancelled")))));
        var service = CreateService(client);
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(
            () => service.InspectAsync(
                Guid.NewGuid(),
                ".mp4",
                cancellationSource.Token));

        Assert.Equal(cancellationSource.Token, exception.CancellationToken);
    }

    private static VideoPreflightClient CreateService(StubVideoPreflightClient client)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GrpcService:DeadlineSeconds"] = "5"
            })
            .Build();

        return new VideoPreflightClient(
            client,
            configuration,
            NullLogger<VideoPreflightClient>.Instance);
    }

    private static AsyncUnaryCall<InspectVideoResponse> CreateCall(
        Task<InspectVideoResponse> responseTask) =>
        new(
            responseTask,
            Task.FromResult(new Metadata()),
            () => new Status(StatusCode.OK, string.Empty),
            () => new Metadata(),
            () => { });

    private sealed class StubVideoPreflightClient(
        Func<CallOptions, AsyncUnaryCall<InspectVideoResponse>> createCall)
        : VideoPreflightService.VideoPreflightServiceClient
    {
        public CallOptions CapturedOptions { get; private set; }

        public override AsyncUnaryCall<InspectVideoResponse> InspectVideoAsync(
            InspectVideoRequest request,
            CallOptions options)
        {
            CapturedOptions = options;
            return createCall(options);
        }

        protected override VideoPreflightService.VideoPreflightServiceClient NewInstance(
            ClientBaseConfiguration configuration) =>
            new StubVideoPreflightClient(createCall);
    }
}
