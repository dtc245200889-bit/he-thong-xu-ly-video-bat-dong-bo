using System.Globalization;
using System.Text;
using System.Text.Json;
using Messaging.Contracts;
using MediaWorker.Models;
using MediaWorker.Services;
using Microsoft.Data.Sqlite;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MediaWorker.Messaging;

public sealed class RabbitMqConsumer(
    IConfiguration configuration,
    VideoProcessingService processingService,
    ILogger<RabbitMqConsumer> logger)
{
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(40),
        TimeSpan.FromSeconds(60)
    ];

    public async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        var settings = configuration.GetSection("RabbitMq");
        var queueName = settings["QueueName"] ?? VideoJobQueues.Main;
        var factory = new ConnectionFactory
        {
            HostName = settings["HostName"] ?? "localhost",
            Port = settings.GetValue("Port", 5672),
            UserName = settings["UserName"] ?? "video_demo",
            Password = settings["Password"] ?? "video_demo_password",
            DispatchConsumersAsync = true,
            AutomaticRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5),
            ContinuationTimeout = TimeSpan.FromSeconds(5)
        };
        var connectionAttempts = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            IConnection? connection = null;
            IModel? channel = null;
            try
            {
                connection = factory.CreateConnection();
                connection.ConnectionShutdown += (_, eventArgs) =>
                    logger.LogWarning(
                        "RabbitMQ consumer connection closed: {Reason}",
                        eventArgs.ReplyText);

                channel = connection.CreateModel();
                DeclareTopology(channel, queueName);
                channel.ConfirmSelect();
                channel.BasicQos(prefetchSize: 0, prefetchCount: 1, global: false);

                var activeChannel = channel;
                var consumer = new AsyncEventingBasicConsumer(activeChannel);
                consumer.Received += (_, eventArgs) =>
                    HandleDeliveryAsync(activeChannel, eventArgs, stoppingToken);
                activeChannel.BasicConsume(queue: queueName, autoAck: false, consumer: consumer);

                connectionAttempts = 0;
                logger.LogInformation("Connected and consuming RabbitMQ queue {QueueName}", queueName);
                await MonitorConnectionAsync(connection, channel, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                var delay = GetConnectionRetryDelay(connectionAttempts++);
                logger.LogWarning(
                    exception,
                    "RabbitMQ consumer could not stay connected; retrying in {DelaySeconds}s",
                    delay.TotalSeconds);
                await DelayBeforeReconnectAsync(delay, stoppingToken);
            }
            finally
            {
                channel?.Dispose();
                connection?.Dispose();
            }
        }
    }

    private async Task MonitorConnectionAsync(
        IConnection connection,
        IModel channel,
        CancellationToken stoppingToken)
    {
        var wasUnavailable = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);

            if (!connection.IsOpen)
            {
                wasUnavailable = true;
                continue;
            }

            if (!channel.IsOpen)
            {
                throw new InvalidOperationException(
                    "RabbitMQ channel closed while its connection remained open.");
            }

            if (wasUnavailable)
            {
                logger.LogInformation("RabbitMQ consumer connection recovered");
                wasUnavailable = false;
            }
        }
    }

    private static void DeclareTopology(IModel channel, string queueName)
    {
        channel.QueueDeclare(
            queue: queueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null);

        channel.ExchangeDeclare(
            exchange: VideoJobQueues.RetryExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            arguments: null);
        channel.QueueDeclare(
            queue: VideoJobQueues.Retry,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object>
            {
                ["x-dead-letter-exchange"] = VideoJobQueues.RetryExchange,
                ["x-dead-letter-routing-key"] = queueName,
                ["x-message-ttl"] = 60_000
            });
        channel.QueueBind(
            queue: queueName,
            exchange: VideoJobQueues.RetryExchange,
            routingKey: queueName);

        channel.ExchangeDeclare(
            exchange: VideoJobQueues.DeadLetterExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            arguments: null);
        channel.QueueDeclare(
            queue: VideoJobQueues.DeadLetter,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null);
        channel.QueueBind(
            queue: VideoJobQueues.DeadLetter,
            exchange: VideoJobQueues.DeadLetterExchange,
            routingKey: VideoJobQueues.DeadLetter);
    }

    private async Task HandleDeliveryAsync(
        IModel channel,
        BasicDeliverEventArgs eventArgs,
        CancellationToken stoppingToken)
    {
        VideoJobMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<VideoJobMessage>(
                eventArgs.Body.Span,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (JsonException exception)
        {
            await MoveMalformedMessageToDeadLetterAsync(
                channel,
                eventArgs,
                exception.Message,
                stoppingToken);
            return;
        }

        if (message is null
            || message.JobId == Guid.Empty
            || message.VideoId == Guid.Empty
            || string.IsNullOrWhiteSpace(message.TaskType))
        {
            await MoveMalformedMessageToDeadLetterAsync(
                channel,
                eventArgs,
                "Message is missing required job fields.",
                stoppingToken);
            return;
        }

        ProcessingResult result;
        try
        {
            result = await processingService.ProcessAsync(message, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            channel.BasicNack(eventArgs.DeliveryTag, multiple: false, requeue: true);
            return;
        }
        catch (Exception exception)
        {
            await RetryOrDeadLetterAsync(
                channel,
                eventArgs,
                message,
                exception,
                stoppingToken);
            return;
        }

        if (result.Disposition == ProcessingDisposition.Busy)
        {
            await ScheduleBusyDeliveryAsync(
                channel,
                eventArgs,
                result.RetryDelay ?? TimeSpan.FromSeconds(5),
                message.JobId,
                stoppingToken);
            return;
        }

        if (result.Disposition == ProcessingDisposition.PermanentFailure)
        {
            try
            {
                await PublishToDeadLetterAsync(
                    channel,
                    eventArgs,
                    "Job failed validation or references a missing database row.",
                    stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Could not move failed job {JobId} to DLQ", message.JobId);
                await DelayBeforeReconnectAsync(TimeSpan.FromSeconds(2), stoppingToken);
                channel.BasicNack(eventArgs.DeliveryTag, multiple: false, requeue: true);
                return;
            }
        }

        channel.BasicAck(eventArgs.DeliveryTag, multiple: false);
    }

    private async Task ScheduleBusyDeliveryAsync(
        IModel channel,
        BasicDeliverEventArgs eventArgs,
        TimeSpan retryDelay,
        Guid jobId,
        CancellationToken stoppingToken)
    {
        var delay = retryDelay > TimeSpan.FromSeconds(60)
            ? TimeSpan.FromSeconds(60)
            : retryDelay;
        try
        {
            PublishAndConfirm(
                channel,
                string.Empty,
                VideoJobQueues.Retry,
                eventArgs,
                CopyHeaders(eventArgs.BasicProperties.Headers),
                delay);
            channel.BasicAck(eventArgs.DeliveryTag, multiple: false);
            logger.LogInformation(
                "Job {JobId} is already leased; delivery delayed for {DelaySeconds}s",
                jobId,
                delay.TotalSeconds);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Could not delay duplicate delivery for job {JobId}", jobId);
            await DelayBeforeReconnectAsync(TimeSpan.FromSeconds(2), stoppingToken);
            channel.BasicNack(eventArgs.DeliveryTag, multiple: false, requeue: true);
        }
    }

    private async Task RetryOrDeadLetterAsync(
        IModel channel,
        BasicDeliverEventArgs eventArgs,
        VideoJobMessage message,
        Exception exception,
        CancellationToken stoppingToken)
    {
        var retryCount = ReadRetryCount(eventArgs.BasicProperties.Headers);
        if (retryCount >= VideoJobQueues.MaximumRetries)
        {
            try
            {
                await processingService.MarkRetryExhaustedAsync(
                    message.JobId,
                    exception.Message,
                    stoppingToken);
            }
            catch (SqliteException databaseException)
            {
                logger.LogError(
                    databaseException,
                    "Could not persist exhausted retry state for job {JobId}",
                    message.JobId);
            }

            await PublishToDeadLetterAsync(
                channel,
                eventArgs,
                $"Retry limit reached: {exception.Message}",
                stoppingToken);
            logger.LogError(
                exception,
                "Job {JobId} moved to DLQ after {RetryCount} retries",
                message.JobId,
                retryCount);
            channel.BasicAck(eventArgs.DeliveryTag, multiple: false);
            return;
        }

        try
        {
            var nextRetry = retryCount + 1;
            var headers = CopyHeaders(eventArgs.BasicProperties.Headers);
            headers[VideoJobQueues.RetryCountHeader] = nextRetry;
            PublishAndConfirm(
                channel,
                string.Empty,
                VideoJobQueues.Retry,
                eventArgs,
                headers,
                RetryDelays[retryCount]);

            logger.LogWarning(
                exception,
                "Job {JobId} will retry ({RetryCount}/{MaximumRetries}) after {DelaySeconds}s",
                message.JobId,
                nextRetry,
                VideoJobQueues.MaximumRetries,
                RetryDelays[retryCount].TotalSeconds);
            channel.BasicAck(eventArgs.DeliveryTag, multiple: false);
        }
        catch (Exception publishException) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(
                publishException,
                "Could not transfer job {JobId} to the retry queue; keeping delivery recoverable",
                message.JobId);
            await DelayBeforeReconnectAsync(TimeSpan.FromSeconds(2), stoppingToken);
            channel.BasicNack(eventArgs.DeliveryTag, multiple: false, requeue: true);
        }
    }

    private async Task MoveMalformedMessageToDeadLetterAsync(
        IModel channel,
        BasicDeliverEventArgs eventArgs,
        string reason,
        CancellationToken stoppingToken)
    {
        try
        {
            await PublishToDeadLetterAsync(channel, eventArgs, reason, stoppingToken);
            logger.LogError("Malformed message moved to DLQ: {Reason}", reason);
            channel.BasicAck(eventArgs.DeliveryTag, multiple: false);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Could not move malformed message to DLQ");
            await DelayBeforeReconnectAsync(TimeSpan.FromSeconds(2), stoppingToken);
            channel.BasicNack(eventArgs.DeliveryTag, multiple: false, requeue: true);
        }
    }

    private static Task PublishToDeadLetterAsync(
        IModel channel,
        BasicDeliverEventArgs eventArgs,
        string reason,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var headers = CopyHeaders(eventArgs.BasicProperties.Headers);
        headers["x-error-reason"] = reason.Length <= 1000 ? reason : reason[..1000];
        headers["x-original-routing-key"] = eventArgs.RoutingKey;
        PublishAndConfirm(
            channel,
            VideoJobQueues.DeadLetterExchange,
            VideoJobQueues.DeadLetter,
            eventArgs,
            headers,
            expiration: null);
        return Task.CompletedTask;
    }

    private static void PublishAndConfirm(
        IModel channel,
        string exchange,
        string routingKey,
        BasicDeliverEventArgs eventArgs,
        IDictionary<string, object> headers,
        TimeSpan? expiration)
    {
        var properties = channel.CreateBasicProperties();
        properties.Persistent = true;
        properties.ContentType = eventArgs.BasicProperties.ContentType;
        properties.CorrelationId = eventArgs.BasicProperties.CorrelationId;
        properties.MessageId = eventArgs.BasicProperties.MessageId;
        properties.Headers = headers;
        if (expiration is not null)
        {
            properties.Expiration = ((long)expiration.Value.TotalMilliseconds)
                .ToString(CultureInfo.InvariantCulture);
        }

        channel.BasicPublish(
            exchange: exchange,
            routingKey: routingKey,
            mandatory: true,
            basicProperties: properties,
            body: eventArgs.Body);
        channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
    }

    private static IDictionary<string, object> CopyHeaders(IDictionary<string, object>? headers) =>
        headers is null
            ? new Dictionary<string, object>()
            : new Dictionary<string, object>(headers);

    private static int ReadRetryCount(IDictionary<string, object>? headers)
    {
        if (headers is null
            || !headers.TryGetValue(VideoJobQueues.RetryCountHeader, out var value))
        {
            return 0;
        }

        return value switch
        {
            byte number => number,
            short number => number,
            int number => number,
            long number when number <= int.MaxValue => (int)number,
            byte[] bytes when int.TryParse(
                Encoding.UTF8.GetString(bytes),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => 0
        };
    }

    private static TimeSpan GetConnectionRetryDelay(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(attempt, 5))));

    private static async Task DelayBeforeReconnectAsync(
        TimeSpan delay,
        CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
