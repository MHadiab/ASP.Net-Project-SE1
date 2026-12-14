using System.Text;
using Ledger_and_Inventory_Service.Entities;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Ledger_and_Inventory_Service.Events;

public sealed class RabbitMqEventPublisher(IOptions<OutboxOptions> options) : IEventPublisher, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IConnection? _connection;
    private IChannel? _channel;

    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.Value.PublishTimeoutMs);
        await _gate.WaitAsync(timeout.Token);
        try
        {
            if (_channel is not { IsOpen: true })
            {
                await ResetAsync();
                var factory = new ConnectionFactory
                {
                    Uri = new Uri(options.Value.RabbitMqUrl), AutomaticRecoveryEnabled = false,
                    RequestedConnectionTimeout = TimeSpan.FromMilliseconds(options.Value.PublishTimeoutMs),
                    ContinuationTimeout = TimeSpan.FromMilliseconds(options.Value.PublishTimeoutMs)
                };
                _connection = await factory.CreateConnectionAsync(timeout.Token);
                _channel = await _connection.CreateChannelAsync(new CreateChannelOptions(
                    publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), timeout.Token);
                await _channel.ExchangeDeclareAsync(EntryPostedEvent.Exchange, ExchangeType.Topic,
                    durable: true, autoDelete: false, cancellationToken: timeout.Token);
            }

            using var envelope = System.Text.Json.JsonDocument.Parse(message.Payload);
            var properties = new BasicProperties
            {
                Persistent = true, ContentType = "application/json", Type = "EntryPosted",
                MessageId = message.EventId.ToString(),
                CorrelationId = envelope.RootElement
                    .GetProperty("correlation_id").GetString()
            };
            await _channel.BasicPublishAsync(EntryPostedEvent.Exchange, message.RoutingKey,
                mandatory: true, basicProperties: properties, body: Encoding.UTF8.GetBytes(message.Payload),
                cancellationToken: timeout.Token);
        }
        catch
        {
            await ResetAsync();
            throw;
        }
        finally { _gate.Release(); }
    }

    private async ValueTask ResetAsync()
    {
        if (_channel is not null) await _channel.DisposeAsync();
        if (_connection is not null) await _connection.DisposeAsync();
        _channel = null;
        _connection = null;
    }

    public async ValueTask DisposeAsync()
    {
        await ResetAsync();
        _gate.Dispose();
    }
}
