using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Events;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class RabbitMqOutboxTests : TestDatabase
{
    [Fact]
    public async Task Confirmed_persistent_delivery_survives_broker_outage_and_repeats_with_the_same_event_id()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await using var broker = new ContainerBuilder("rabbitmq:4.2-management")
            .WithEnvironment("RABBITMQ_DEFAULT_USER", "outbox-test")
            .WithEnvironment("RABBITMQ_DEFAULT_PASS", "outbox-test")
            .WithPortBinding(5672, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(5672))
            .Build();
        await broker.StartAsync(ct);
        var url = $"amqp://outbox-test:outbox-test@{broker.Hostname}:{broker.GetMappedPublicPort(5672)}/";
        var factory = new ConnectionFactory
        {
            Uri = new Uri(url), AutomaticRecoveryEnabled = false,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(3), ContinuationTimeout = TimeSpan.FromSeconds(3)
        };
        var publisherOptions = new OutboxOptions { RabbitMqUrl = url, PublishTimeoutMs = 3000 };
        await using var publisher = new RabbitMqEventPublisher(Options.Create(publisherOptions));
        await using (await ConnectWhenReadyAsync(factory, ct)) { }

        var first = await PostAsync(ct);
        await using (var db = CreateContext())
        {
            var error = await Assert.ThrowsAnyAsync<PublishException>(() => Dispatcher(db, publisher).DispatchNextAsync(ct));
            Assert.True(error.IsReturn);
        }
        Assert.Null((await FindAsync(first.EventId, ct)).PublishedAt);

        await using (var connection = await factory.CreateConnectionAsync(ct))
        await using (var channel = await connection.CreateChannelAsync(cancellationToken: ct))
        {
            await DeclareConsumerAsync(channel, ct);
            await RetryNowAsync(first.EventId, ct);
            await using (var db = CreateContext())
                await Assert.ThrowsAsync<IOException>(() => Dispatcher(db,
                    new FailAfterConfirmation(publisher)).DispatchNextAsync(ct));
            Assert.Null((await FindAsync(first.EventId, ct)).PublishedAt);
            await RetryNowAsync(first.EventId, ct);
            await using (var db = CreateContext()) Assert.True(await Dispatcher(db, publisher).DispatchNextAsync(ct));
            Assert.NotNull((await FindAsync(first.EventId, ct)).PublishedAt);
            var original = await ReceiveAsync(channel, ct);
            var duplicate = await ReceiveAsync(channel, ct);
            AssertMessage(first, original);
            AssertMessage(first, duplicate);
            Assert.Equal(original.Body.ToArray(), duplicate.Body.ToArray());
        }

        await broker.StopAsync(ct);
        var pending = await PostAsync(ct);
        await using (var db = CreateContext())
            await Assert.ThrowsAnyAsync<Exception>(() => Dispatcher(db, publisher).DispatchNextAsync(ct));
        Assert.Null((await FindAsync(pending.EventId, ct)).PublishedAt);
        await using (var verify = CreateContext())
            Assert.True(await verify.JournalEntries.AnyAsync(entry => entry.Id == pending.AggregateId, ct));

        await broker.StartAsync(ct);
        publisherOptions.RabbitMqUrl = $"amqp://outbox-test:outbox-test@{broker.Hostname}:{broker.GetMappedPublicPort(5672)}/";
        factory.Uri = new Uri(publisherOptions.RabbitMqUrl);
        await RetryNowAsync(pending.EventId, ct);
        await using (var connection = await ConnectWhenReadyAsync(factory, ct))
        await using (var channel = await connection.CreateChannelAsync(cancellationToken: ct))
        {
            await DeclareConsumerAsync(channel, ct);
            await using (var db = CreateContext()) Assert.True(await Dispatcher(db, publisher).DispatchNextAsync(ct));
            AssertMessage(pending, await ReceiveAsync(channel, ct));
            Assert.NotNull((await FindAsync(pending.EventId, ct)).PublishedAt);
            await using var empty = CreateContext();
            Assert.False(await Dispatcher(empty, publisher).DispatchNextAsync(ct));
        }
    }

    private static OutboxDispatcher Dispatcher(AppDbContext db, IEventPublisher publisher) =>
        new(db, publisher, NullLogger<OutboxDispatcher>.Instance);

    private async Task RetryNowAsync(Guid eventId, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.Set<OutboxMessage>().Where(row => row.EventId == eventId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.NextAttemptAt, (DateTimeOffset?)null), ct);
    }

    private static async Task<IConnection> ConnectWhenReadyAsync(ConnectionFactory factory, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            try { return await factory.CreateConnectionAsync(timeout.Token); }
            catch (BrokerUnreachableException) when (!timeout.IsCancellationRequested)
            {
                await Task.Delay(200, timeout.Token);
            }
        }
    }

    private async Task<OutboxMessage> FindAsync(Guid eventId, CancellationToken ct)
    {
        await using var db = CreateContext();
        return await db.Set<OutboxMessage>().AsNoTracking().SingleAsync(row => row.EventId == eventId, ct);
    }

    private async Task<OutboxMessage> PostAsync(CancellationToken ct)
    {
        await using var db = CreateContext();
        var source = Guid.NewGuid();
        var destination = Guid.NewGuid();
        db.LedgerAccounts.AddRange(new LedgerAccount
        {
            Id = source, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = source, BookBalance = 100 }
        }, new LedgerAccount
        {
            Id = destination, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = destination }
        });
        await db.SaveChangesAsync(ct);
        var entry = await new PostingService(db).PostAsync(new JournalEntry
        {
            EntryType = JournalEntryType.TRANSFER_INTERNAL, ReferenceType = "TRANSFER",
            ReferenceId = Guid.NewGuid(), CorrelationId = "rabbitmq-outbox-test", CreatedBy = "test",
            Lines = new List<JournalLine>
            {
                new() { AccountId = source, Direction = JournalDirection.DEBIT, Amount = 30 },
                new() { AccountId = destination, Direction = JournalDirection.CREDIT, Amount = 30 }
            }
        }, ct);
        return await db.Set<OutboxMessage>().SingleAsync(row => row.AggregateId == entry.Id, ct);
    }

    private static async Task DeclareConsumerAsync(IChannel channel, CancellationToken ct)
    {
        await channel.ExchangeDeclareAsync(EntryPostedEvent.Exchange, ExchangeType.Topic,
            durable: true, autoDelete: false, cancellationToken: ct);
        await channel.QueueDeclareAsync("risk.velocity-counters", durable: true, exclusive: false,
            autoDelete: false, cancellationToken: ct);
        await channel.QueueBindAsync("risk.velocity-counters", EntryPostedEvent.Exchange,
            EntryPostedEvent.RoutingKey, cancellationToken: ct);
    }

    private static async Task<BasicGetResult> ReceiveAsync(IChannel channel, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var message = await channel.BasicGetAsync("risk.velocity-counters", autoAck: true, timeout.Token);
            if (message is not null) return message;
            await Task.Delay(100, timeout.Token);
        }
    }

    private static void AssertMessage(OutboxMessage expected, BasicGetResult actual)
    {
        Assert.Equal(EntryPostedEvent.RoutingKey, actual.RoutingKey);
        Assert.Equal(expected.EventId.ToString(), actual.BasicProperties.MessageId);
        Assert.Equal("application/json", actual.BasicProperties.ContentType);
        Assert.True(actual.BasicProperties.Persistent);
        Assert.Equal("rabbitmq-outbox-test", actual.BasicProperties.CorrelationId);
        using var envelope = JsonDocument.Parse(actual.Body);
        Assert.Equal(expected.EventId, envelope.RootElement.GetProperty("event_id").GetGuid());
        Assert.Equal(expected.CreatedAt, envelope.RootElement.GetProperty("occurred_at").GetDateTimeOffset());
        using var stored = JsonDocument.Parse(expected.Payload);
        Assert.True(JsonElement.DeepEquals(stored.RootElement, envelope.RootElement));
    }

    private sealed class FailAfterConfirmation(IEventPublisher inner) : IEventPublisher
    {
        public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
        {
            await inner.PublishAsync(message, ct);
            throw new IOException("Simulated interruption after broker confirmation, before marking published");
        }
    }
}
