using System.Net.Http.Json;
using MediaWorker.Models;

namespace MediaWorker.Services;

public sealed class JobStatusNotifier
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<JobStatusNotifier> _logger;

    public JobStatusNotifier(
        IConfiguration configuration,
        ILogger<JobStatusNotifier> logger)
    {
        var baseUrl = configuration["MediaApi:BaseUrl"] ?? "http://localhost:5000";
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(5)
        };
        _logger = logger;
    }

    public async Task NotifyAsync(
        JobStatusNotification notification,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.PostAsJsonAsync(
                $"internal/jobs/{notification.JobId}/status",
                notification,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogWarning(
                    "Could not publish status notification for job {JobId}: HTTP {StatusCode} {Body}",
                    notification.JobId,
                    (int)response.StatusCode,
                    body);
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                ex,
                "MediaApi is unavailable while publishing status for job {JobId}",
                notification.JobId);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Timed out while publishing status for job {JobId}",
                notification.JobId);
        }
    }
}
