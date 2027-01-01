using System.Text.Json;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Events;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class OutboxTests : TestDatabase
{
    private async Task<JournalEntry> CreateTransferAsync()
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
        await db.SaveChangesAsync();
        return new JournalEntry
        {
            EntryType = JournalEntryType.TRANSFER_INTERNAL, ReferenceType = "TRANSFER",
            ReferenceId = Guid.NewGuid(), CorrelationId = "outbox-test", CreatedBy = "test",
            Lines = new List<JournalLine>
            {
                new() { AccountId = source, Direction = JournalDirection.DEBIT, Amount = 30 },
                new() { AccountId = destination, Direction = JournalDirection.CREDIT, Amount = 30 }
            }
        };
    }

    [Fact]
    public async Task Posting_commits_one_complete_event_with_the_entry_and_balances()
    {
        var entry = await CreateTransferAsync();
        await using (var db = CreateContext()) await new PostingService(db).PostAsync(entry);
        await using var verify = CreateContext();
        var message = await verify.Set<OutboxMessage>().SingleAsync();
        Assert.Equal(entry.Id, message.AggregateId);
        Assert.Equal(EntryPostedEvent.RoutingKey, message.RoutingKey);
        Assert.Null(message.PublishedAt);
        using var payload = JsonDocument.Parse(message.Payload);
        var envelope = payload.RootElement;
        Assert.Equal(message.EventId, envelope.GetProperty("event_id").GetGuid());
        Assert.Equal("EntryPosted", envelope.GetProperty("event_type").GetString());
        Assert.Equal(1, envelope.GetProperty("event_version").GetInt32());
        Assert.Equal("ledger", envelope.GetProperty("producer").GetString());
        Assert.Equal(entry.Id, envelope.GetProperty("aggregate_id").GetGuid());
        Assert.Equal(entry.PostedAt, envelope.GetProperty("occurred_at").GetDateTimeOffset());
        Assert.Equal("outbox-test", envelope.GetProperty("correlation_id").GetString());
        var data = envelope.GetProperty("data");
        Assert.Equal(entry.Id, data.GetProperty("entry_id").GetGuid());
        Assert.Equal(entry.EntryNumber, data.GetProperty("entry_number").GetInt64());
        Assert.Equal("TRANSFER_INTERNAL", data.GetProperty("entry_type").GetString());
        Assert.Equal(entry.ReferenceId, data.GetProperty("reference_id").GetGuid());
        Assert.Equal(entry.PostedAt, data.GetProperty("posted_at").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("reverses_entry_id").ValueKind);
        Assert.Equal("IRR", data.GetProperty("currency").GetString());
        Assert.Equal(2, data.GetProperty("lines").GetArrayLength());
        Assert.Equal("DEBIT", data.GetProperty("lines")[0].GetProperty("direction").GetString());
        Assert.Equal(30L, data.GetProperty("lines")[0].GetProperty("amount").GetInt64());
        Assert.Equal(70L, (await verify.AccountBalances.FindAsync(entry.Lines.First().AccountId))!.BookBalance);
    }

    [Fact]
    public async Task Caller_rollback_removes_the_entry_balances_and_event_together()
    {
        var entry = await CreateTransferAsync();
        await using (var db = CreateContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await new PostingService(db).PostAsync(entry);
            Assert.Single(await db.Set<OutboxMessage>().ToListAsync());
            await using (var outside = CreateContext())
            {
                Assert.False(await outside.JournalEntries.AnyAsync());
                Assert.False(await outside.Set<OutboxMessage>().AnyAsync());
            }
            await transaction.RollbackAsync();
        }
        await using var verify = CreateContext();
        Assert.False(await verify.JournalEntries.AnyAsync());
        Assert.False(await verify.Set<OutboxMessage>().AnyAsync());
        Assert.Equal(100L, (await verify.AccountBalances.FindAsync(entry.Lines.First().AccountId))!.BookBalance);
    }

    [Fact]
    public async Task Outbox_insert_failure_rolls_back_previously_saved_journal_and_balances()
    {
        var entry = await CreateTransferAsync();
        await using (var db = CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE outbox ADD CONSTRAINT reject_event CHECK (false)
                """);
            await Assert.ThrowsAsync<DbUpdateException>(() => new PostingService(db).PostAsync(entry));
        }
        await using var verify = CreateContext();
        Assert.False(await verify.JournalEntries.AnyAsync());
        Assert.False(await verify.Set<OutboxMessage>().AnyAsync());
        Assert.Equal(100L, (await verify.AccountBalances.FindAsync(entry.Lines.First().AccountId))!.BookBalance);
    }

    [Fact]
    public async Task Competing_relays_skip_a_locked_event()
    {
        var entry = await CreateTransferAsync();
        await using (var db = CreateContext()) await new PostingService(db).PostAsync(entry);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var publisher = new BlockingPublisher();
        await using var firstDb = CreateContext();
        await using var secondDb = CreateContext();
        var first = new OutboxDispatcher(firstDb, publisher, NullLogger<OutboxDispatcher>.Instance)
            .DispatchNextAsync(timeout.Token);
        await publisher.Started.Task.WaitAsync(timeout.Token);
        try
        {
            Assert.False(await new OutboxDispatcher(secondDb, publisher, NullLogger<OutboxDispatcher>.Instance)
                .DispatchNextAsync(timeout.Token));
            using var updateTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await secondDb.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE outbox SET attempt_count = attempt_count WHERE aggregate_id = {entry.Id}
                """, updateTimeout.Token);
        }
        finally { publisher.Release.TrySetResult(); }
        Assert.True(await first);
        Assert.Equal(1, publisher.Calls);
    }

    private sealed class BlockingPublisher : IEventPublisher
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }

        public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
        {
            Calls++;
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task Failed_event_is_deferred_and_quarantined_without_blocking_the_next_event()
    {
        var firstEntry = await CreateTransferAsync();
        var secondEntry = await CreateTransferAsync();
        await using (var db = CreateContext())
        {
            await new PostingService(db).PostAsync(firstEntry);
            await new PostingService(db).PostAsync(secondEntry);
        }
        await using var dispatcherDb = CreateContext();
        var publisher = new SelectivePublisher(firstEntry.Id);
        var dispatcher = new OutboxDispatcher(dispatcherDb, publisher, NullLogger<OutboxDispatcher>.Instance,
            Options.Create(new OutboxOptions { MaxAttempts = 2, RetryBaseDelayMs = 60000 }));
        await Assert.ThrowsAsync<IOException>(() => dispatcher.DispatchNextAsync(default));
        Assert.True(await dispatcher.DispatchNextAsync(default));
        await using var verify = CreateContext();
        var first = await verify.Set<OutboxMessage>().AsNoTracking().SingleAsync(row => row.AggregateId == firstEntry.Id);
        Assert.Equal(1, first.AttemptCount);
        Assert.NotNull(first.NextAttemptAt);
        Assert.NotNull((await verify.Set<OutboxMessage>().AsNoTracking().SingleAsync(row => row.AggregateId == secondEntry.Id)).PublishedAt);
        await verify.Set<OutboxMessage>().Where(row => row.EventId == first.EventId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.NextAttemptAt, (DateTimeOffset?)null));
        await Assert.ThrowsAsync<IOException>(() => dispatcher.DispatchNextAsync(default));
        first = await verify.Set<OutboxMessage>().AsNoTracking().SingleAsync(row => row.EventId == first.EventId);
        Assert.Equal(2, first.AttemptCount);
        Assert.NotNull(first.QuarantinedAt);
        Assert.Null(first.PublishedAt);
        Assert.False(await dispatcher.DispatchNextAsync(default));
    }

    private sealed class SelectivePublisher(Guid failingAggregate) : IEventPublisher
    {
        public Task PublishAsync(OutboxMessage message, CancellationToken ct) =>
            message.AggregateId == failingAggregate ? Task.FromException(new IOException("failure")) : Task.CompletedTask;
    }
}
