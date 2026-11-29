using Microsoft.AspNetCore.SignalR;

namespace MediaApi.Hubs;

public sealed class VideoProcessingHub : Hub
{
    public Task WatchJob(string jobId)
    {
        if (!Guid.TryParse(jobId, out var id))
        {
            throw new HubException("Job ID không hợp lệ.");
        }

        return Groups.AddToGroupAsync(Context.ConnectionId, JobGroup(id));
    }

    public Task StopWatchingJob(string jobId)
    {
        if (!Guid.TryParse(jobId, out var id))
        {
            throw new HubException("Job ID không hợp lệ.");
        }

        return Groups.RemoveFromGroupAsync(Context.ConnectionId, JobGroup(id));
    }

    public static string JobGroup(Guid jobId) => $"job:{jobId}";
}
