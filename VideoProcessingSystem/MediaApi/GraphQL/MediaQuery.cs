using HotChocolate;
using MediaApi.Models;
using MediaApi.Services;

namespace MediaApi.GraphQL;

public sealed class MediaQuery
{
    [GraphQLName("videos")]
    public async Task<IReadOnlyList<VideoDto>> GetVideosAsync(
        [Service] VideoService videoService,
        CancellationToken cancellationToken)
    {
        var videos = await videoService.GetAllAsync(cancellationToken);
        return videos.Select(VideoDto.From).ToArray();
    }

    [GraphQLName("video")]
    public async Task<VideoDto?> GetVideoAsync(
        [Service] VideoService videoService,
        Guid id,
        CancellationToken cancellationToken)
    {
        var video = await videoService.GetByIdAsync(id, cancellationToken);
        return video is null ? null : VideoDto.From(video);
    }

    [GraphQLName("jobs")]
    public async Task<IReadOnlyList<JobDto>> GetJobsAsync(
        [Service] JobService jobService,
        CancellationToken cancellationToken)
    {
        var jobs = await jobService.GetAllAsync(cancellationToken);
        return jobs.Select(JobDto.From).ToArray();
    }

    [GraphQLName("job")]
    public async Task<JobDto?> GetJobAsync(
        [Service] JobService jobService,
        Guid id,
        CancellationToken cancellationToken)
    {
        var job = await jobService.GetByIdAsync(id, cancellationToken);
        return job is null ? null : JobDto.From(job);
    }
}
