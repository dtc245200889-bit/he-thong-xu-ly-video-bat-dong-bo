using System.Net.Sockets;
using System.Text.Json;
using Messaging.Contracts;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace MediaApi.Messaging;

public sealed class RabbitMqPublisher : IDisposable
{
    private readonly ConnectionFactory _factory;
    private readonly string _queueName;
    private readonly ILogger<RabbitMqPublisher> _logger;
    private readonly object _sync = new();
    private IConnection? _connection;
    private IModel? _channel;
    private string? _lastReturnedCorrelationId;
    private int _connectionInterrupted;

    public RabbitMqPublisher(
        IConfiguration configuration,
        ILogger<RabbitMqPublisher> logger)
    {
        var settings = configuration.GetSection("RabbitMq");
        _queueName = settings["QueueName"] ?? VideoJobQueues.Main;
        _logger = logger;
        _factory = new ConnectionFactory
        {
            HostName = settings["HostName"] ?? "localhost",
            Port = settings.GetValue("Port", 5672),
            UserName = settings["UserName"] ?? "video_demo",
            Password = settings["Password"] ?? "video_demo_password",
            AutomaticRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5),
            ContinuationTimeout = TimeSpan.FromSeconds(5)
        };
    }

    public void Publish(VideoJobMessage message)
    {
        lock (_sync)
        {
            try
            {
                EnsureChannel();

                var properties = _channel!.CreateBasicProperties();
                properties.Persistent = true;
                properties.CorrelationId = Guid.NewGuid().ToString("N");
                var body = JsonSerializer.SerializeToUtf8Bytes(message);
                Interlocked.Exchange(ref _lastReturnedCorrelationId, null);

                _channel.BasicPublish(
                    exchange: string.Empty,
                    routingKey: _queueName,
                    mandatory: true,
                    basicProperties: properties,
                    body: body);
                _channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));

                if (Interlocked.CompareExchange(ref _lastReturnedCorrelationId, null, null)
                    == properties.CorrelationId)
                {
                    throw new RabbitMqPublishException(
                        "RabbitMQ returned the job message because it was unroutable.",
                        new InvalidOperationException("The job message had no matching queue."));
                }
            }
            catch (Exception ex) when (
                ex is BrokerUnreachableException
                    or AlreadyClosedException
                    or OperationInterruptedException
                    or TimeoutException
                    or IOException
                    or SocketException)
            {
                ResetChannel();
                throw new RabbitMqPublishException(
                    "RabbitMQ did not confirm the job message.",
                    ex);
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            ResetChannel();
        }
    }

    private void EnsureChannel()
    {
        if (_connection?.IsOpen == true && _channel?.IsOpen == true)
        {
            if (Interlocked.Exchange(ref _connectionInterrupted, 0) == 1)
            {
                _logger.LogInformation("RabbitMQ publisher connection recovered");
            }

            return;
        }

        ResetChannel();
        _connection = _factory.CreateConnection();
        _connection.ConnectionShutdown += (_, eventArgs) =>
        {
            Interlocked.Exchange(ref _connectionInterrupted, 1);
            _logger.LogWarning(
                "RabbitMQ publisher connection closed: {Reason}",
                eventArgs.ReplyText);
        };
        _channel = _connection.CreateModel();
        _channel.BasicReturn += (_, eventArgs) =>
            Interlocked.Exchange(
                ref _lastReturnedCorrelationId,
                eventArgs.BasicProperties?.CorrelationId);
        _channel.QueueDeclare(
            queue: _queueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null);
        _channel.ConfirmSelect();
        _logger.LogInformation("Connected to RabbitMQ publisher queue {QueueName}", _queueName);
    }

    private void ResetChannel()
    {
        _channel?.Dispose();
        _connection?.Dispose();
        _channel = null;
        _connection = null;
    }
}

public sealed class RabbitMqPublishException(string message, Exception innerException)
    : Exception(message, innerException);
