using MediaApi.Models;
using MediaApi.Services;
using Microsoft.AspNetCore.Mvc;

namespace MediaApi.Controllers;

[ApiController]
[Route("internal/jobs")]
public sealed class JobNotificationsController(
    JobStatusNotifier statusNotifier,
    ILogger<JobNotificationsController> logger) : ControllerBase
{
    [HttpPost("{jobId:guid}/status")]
    public async Task<IActionResult> Notify(
        Guid jobId,
        JobStatusNotification notification,
        CancellationToken cancellationToken)
    {
        if (notification.JobId != jobId)
        {
            return BadRequest(new ApiError(
                "JOB_ID_MISMATCH",
                "Job ID trong đường dẫn phải trùng với Job ID trong nội dung thông báo."));
        }

        await statusNotifier.NotifyAsync(notification);
        logger.LogInformation(
            "Published status notification for job {JobId}: {Status} ({Progress}%)",
            jobId,
            notification.Status,
            notification.Progress);
        return NoContent();
    }
}
