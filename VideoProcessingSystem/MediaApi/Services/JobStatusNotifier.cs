using MediaApi.Hubs;
using MediaApi.Models;
using Microsoft.AspNetCore.SignalR;

namespace MediaApi.Services;

public sealed class JobStatusNotifier(IHubContext<VideoProcessingHub> hubContext)
{
    public Task NotifyAsync(JobStatusNotification notification) =>
        hubContext.Clients
            .Group(VideoProcessingHub.JobGroup(notification.JobId))
            .SendAsync("JobStatusChanged", notification);
}
