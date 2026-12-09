using System.Net;
using System.Text;
using System.Text.Json;
using BTCPayServer.RockstarDev.Plugins.BitcoinStacker.Controllers;
using BTCPayServer.RockstarDev.Plugins.BitcoinStacker.Data;
using BTCPayServer.RockstarDev.Plugins.BitcoinStacker.Data.Models;
using BTCPayServer.RockstarDev.Plugins.BitcoinStacker.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Strike.Client;
using Xunit;

namespace BTCPayServer.Plugins.Tests.BitcoinStackerTests;

public class ExchangeOrderExecutionTests
{
    [Fact]
    public async Task LostDepositSaveCannotStartAnotherDepositOrConversion()
    {
        using var f = new Fixture();
        var id = await f.Seed(DbExchangeOrder.States.Created);
        f.Failure.State = DbExchangeOrder.States.DepositWaiting;
        await using (var db = f.Context())
            await Assert.ThrowsAsync<DbUpdateException>(() => ExchangeOrderExecution.CreateDeposit(
                db, db.ExchangeOrders.Single(), f.Client, Guid.NewGuid(), default));

        await using var retry = f.Context();
        var order = await retry.ExchangeOrders.SingleAsync();
        Assert.Equal(DbExchangeOrder.States.DepositSubmitting, order.State);
        Assert.False(await ExchangeOrderExecution.CreateDeposit(retry, order, f.Client, Guid.NewGuid(), default));
        Assert.False(await ExchangeOrderExecution.Convert(retry, order, f.Client, default));
        Assert.Equal(1, f.Http.Deposits);
        Assert.Equal(0, f.Http.Quotes);
        Assert.Equal(id.ToString(), f.Http.DepositKey);
    }

    [Fact]
    public async Task LostCompletionSaveReconcilesTheOriginalQuoteWithoutBuyingAgain()
    {
        using var f = new Fixture();
        await f.Seed(DbExchangeOrder.States.DepositWaiting);
        f.Failure.State = DbExchangeOrder.States.Completed;
        await using (var db = f.Context())
            await Assert.ThrowsAsync<DbUpdateException>(() => ExchangeOrderExecution.Convert(db, db.ExchangeOrders.Single(), f.Client, default));

        await using var retry = f.Context();
        var order = await retry.ExchangeOrders.SingleAsync();
        Assert.Equal(DbExchangeOrder.States.ConversionSubmitting, order.State);
        Assert.False(await ExchangeOrderExecution.Convert(retry, order, f.Client, default));
        await ExchangeOrderExecution.RefreshConversion(retry, order, f.Client, default);
        Assert.Equal(DbExchangeOrder.States.Completed, order.State);
        Assert.Equal(0.001m, order.TargetAmount);
        Assert.Equal(1, f.Http.Quotes);
        Assert.Equal(1, f.Http.Executions);
        Assert.Equal(f.Http.QuoteId, f.Http.LastReadQuote);
        Assert.True(Guid.TryParse(f.Http.QuoteKey, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostResponseDoesNotRepeatTheExternalOperation(bool deposit)
    {
        using var f = new Fixture();
        await f.Seed(deposit ? DbExchangeOrder.States.Created : DbExchangeOrder.States.DepositWaiting);
        f.Http.LoseResponse = true;
        await using (var db = f.Context())
        {
            var order = await db.ExchangeOrders.SingleAsync();
            if (deposit)
                Assert.False(await ExchangeOrderExecution.CreateDeposit(db, order, f.Client, Guid.NewGuid(), default));
            else
                // The execution response was lost, but GET confirms this exact quote completed.
                Assert.True(await ExchangeOrderExecution.Convert(db, order, f.Client, default));
        }
        await using var retry = f.Context();
        var retryOrder = await retry.ExchangeOrders.SingleAsync();
        Assert.False(await ExchangeOrderExecution.CreateDeposit(retry, retryOrder, f.Client, Guid.NewGuid(), default));
        Assert.False(await ExchangeOrderExecution.Convert(retry, retryOrder, f.Client, default));
        Assert.Equal(deposit ? 1 : 0, f.Http.Deposits);
        Assert.Equal(deposit ? 0 : 1, f.Http.Executions);
    }

    [Fact]
    public async Task ConcurrentStaleContextCannotClaimAnOrderTwice()
    {
        using var f = new Fixture();
        await f.Seed(DbExchangeOrder.States.Created);
        await using var first = f.Context();
        await using var second = f.Context();
        var firstOrder = await first.ExchangeOrders.SingleAsync();
        var staleOrder = await second.ExchangeOrders.SingleAsync();
        f.Http.OnDeposit = async () => Assert.False(await ExchangeOrderExecution.Convert(second, staleOrder, f.Client, default));
        Assert.True(await ExchangeOrderExecution.CreateDeposit(first, firstOrder, f.Client, Guid.NewGuid(), default));
        Assert.Equal(1, f.Http.Deposits);
        Assert.Equal(0, f.Http.Quotes);
    }

    [Fact]
    public async Task StaleDepositFailureCannotOverwriteAnAcceptedConversion()
    {
        using var f = new Fixture();
        await f.Seed(DbExchangeOrder.States.DepositWaiting);
        await using var heartbeat = f.Context();
        var staleOrder = await heartbeat.ExchangeOrders.SingleAsync();
        f.Http.QuoteState = "PENDING";
        await using (var manual = f.Context())
            Assert.True(await ExchangeOrderExecution.Convert(manual,
                await manual.ExchangeOrders.SingleAsync(), f.Client, default));

        Assert.False(await ExchangeOrderExecution.MarkDepositError(heartbeat, staleOrder, new { error = "deposit failed" }, default));
        Assert.Equal(DbExchangeOrder.States.ConversionSubmitting, staleOrder.State);
        Assert.Empty(await heartbeat.ExchangeOrderLogs.Where(l => l.Event == DbExchangeOrderLog.Events.Error).ToListAsync());

        f.Http.QuoteState = "COMPLETED";
        await ExchangeOrderExecution.RefreshConversion(heartbeat, staleOrder, f.Client, default);
        await using var read = f.Context();
        Assert.Equal(DbExchangeOrder.States.Completed, (await read.ExchangeOrders.SingleAsync()).State);
        Assert.Equal(1, f.Http.Executions);
    }

    [Fact]
    public async Task DepositFailureMarksAndLogsOnlyAWaitingOrder()
    {
        using var f = new Fixture();
        await f.Seed(DbExchangeOrder.States.DepositWaiting);
        await using var db = f.Context();
        var order = await db.ExchangeOrders.SingleAsync();
        Assert.True(await ExchangeOrderExecution.MarkDepositError(db, order, new { error = "deposit failed" }, default));
        Assert.Equal(DbExchangeOrder.States.Error, order.State);
        Assert.False(await ExchangeOrderExecution.MarkDepositError(db, order, new { error = "deposit failed again" }, default));
        Assert.Single(await db.ExchangeOrderLogs.Where(l => l.Event == DbExchangeOrderLog.Events.Error).ToListAsync());
    }

    [Fact]
    public async Task ManualCentPrecisionIsSavedWhenTheOrderIsClaimed()
    {
        using var f = new Fixture();
        await f.Seed(DbExchangeOrder.States.Created);
        await using var db = f.Context();
        var order = await db.ExchangeOrders.SingleAsync();
        order.Amount = 100.129m;
        await db.SaveChangesAsync();
        order.Amount = Math.Truncate(order.Amount * 100) / 100;
        Assert.True(await ExchangeOrderExecution.Convert(db, order, f.Client, default));
        await using var read = f.Context();
        Assert.Equal(100.12m, (await read.ExchangeOrders.SingleAsync()).Amount);
        Assert.Equal(1, f.Http.Executions);
    }

    [Fact]
    public async Task QuoteMustBeDurableBeforeExecution()
    {
        using var f = new Fixture();
        await f.Seed(DbExchangeOrder.States.DepositWaiting);
        f.Failure.QuoteLog = true;
        await using var db = f.Context();
        await Assert.ThrowsAsync<DbUpdateException>(() => ExchangeOrderExecution.Convert(db, db.ExchangeOrders.Single(), f.Client, default));
        Assert.Equal(1, f.Http.Quotes);
        Assert.Equal(0, f.Http.Executions);
    }

    [Fact]
    public async Task AcceptedQuoteStaysPendingUntilStrikeConfirmsCompletion()
    {
        using var f = new Fixture();
        await f.Seed(DbExchangeOrder.States.DepositWaiting);
        f.Http.QuoteState = "PENDING";
        await using var db = f.Context();
        var order = await db.ExchangeOrders.SingleAsync();
        Assert.True(await ExchangeOrderExecution.Convert(db, order, f.Client, default));
        Assert.Equal(DbExchangeOrder.States.ConversionSubmitting, order.State);
        Assert.Null(order.TargetAmount);
        f.Http.QuoteState = "COMPLETED";
        await ExchangeOrderExecution.RefreshConversion(db, order, f.Client, default);
        Assert.Equal(DbExchangeOrder.States.Completed, order.State);
        Assert.Equal(1, f.Http.Executions);
    }

    [Theory]
    [InlineData(DbExchangeOrder.States.Created, DbExchangeOrderLog.Events.CreatingDeposit)]
    [InlineData(DbExchangeOrder.States.DepositWaiting, DbExchangeOrderLog.Events.ExecutingExchange)]
    public async Task LegacyAttemptsRequireReview(DbExchangeOrder.States state, DbExchangeOrderLog.Events priorEvent)
    {
        using var f = new Fixture();
        var id = await f.Seed(state);
        await using var db = f.Context();
        db.AddExchangeOrderLogs(id, priorEvent, new { });
        await db.SaveChangesAsync();
        var order = await db.ExchangeOrders.SingleAsync();
        Assert.False(await ExchangeOrderExecution.Convert(db, order, f.Client, default));
        Assert.False(await ExchangeOrderExecution.CreateDeposit(db, order, f.Client, Guid.NewGuid(), default));
        Assert.Equal(DbExchangeOrder.States.ReviewRequired, order.State);
        Assert.Equal(0, f.Http.Deposits + f.Http.Quotes + f.Http.Executions);
    }

    [Theory]
    [InlineData(DbExchangeOrder.States.Completed)]
    [InlineData(DbExchangeOrder.States.Error)]
    [InlineData(DbExchangeOrder.States.DepositSubmitting)]
    [InlineData(DbExchangeOrder.States.ConversionSubmitting)]
    [InlineData(DbExchangeOrder.States.ReviewRequired)]
    public async Task TerminalAndUncertainStatesCannotBeForcedOrReset(DbExchangeOrder.States state)
    {
        using var f = new Fixture();
        await f.Seed(state);
        await using var db = f.Context();
        Assert.False(await ExchangeOrderExecution.Convert(db, db.ExchangeOrders.Single(), f.Client, default));
        var controller = new ExchangeOrderController(null!, null!, null!);
        Assert.IsType<BadRequestObjectResult>(controller.SwitchState(Guid.NewGuid(), DbExchangeOrder.States.Created));
        Assert.Equal(0, f.Http.Quotes);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly SqliteConnection? _connection;
        private readonly DbContextOptions<PluginDbContext> _options;
        public readonly SaveFailure Failure = new();
        public readonly StrikePeer Http = new();
        public StrikeClient Client { get; }
        public Fixture()
        {
            var options = new DbContextOptionsBuilder<PluginDbContext>().AddInterceptors(Failure);
            var postgres = Environment.GetEnvironmentVariable("STACKER_TEST_POSTGRES");
            if (string.IsNullOrEmpty(postgres))
            {
                _connection = new SqliteConnection("Data Source=:memory:");
                _connection.Open();
                options.UseSqlite(_connection);
            }
            else
            {
                // Optional integration run: use a separate disposable database for every test.
                var connection = new NpgsqlConnectionStringBuilder(postgres) { Database = "stacker_" + Guid.NewGuid().ToString("N") };
                options.UseNpgsql(connection.ConnectionString);
            }
            _options = options.Options;
            using var db = Context();
            db.Database.EnsureCreated();
            Client = new StrikeClient(StrikeEnvironment.Development, "test-only", Http);
        }
        public PluginDbContext Context() => new(_options);
        public async Task<Guid> Seed(DbExchangeOrder.States state)
        {
            await using var db = Context();
            var order = new DbExchangeOrder
            {
                Id = Guid.NewGuid(), StoreId = "store", State = state, Amount = 100,
                Operation = DbExchangeOrder.Operations.BuyBitcoin, Created = DateTimeOffset.UtcNow
            };
            db.ExchangeOrders.Add(order);
            await db.SaveChangesAsync();
            return order.Id;
        }
        public void Dispose()
        {
            if (_connection != null)
                _connection.Dispose();
            else
            {
                using var db = Context();
                db.Database.EnsureDeleted();
            }
        }
    }

    private sealed class SaveFailure : SaveChangesInterceptor
    {
        public DbExchangeOrder.States? State;
        public bool QuoteLog;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = eventData.Context!;
            if ((State.HasValue && db.ChangeTracker.Entries<DbExchangeOrder>().Any(e => e.Entity.State == State)) ||
                (QuoteLog && db.ChangeTracker.Entries<DbExchangeOrderLog>().Any(e => e.State == EntityState.Added && e.Entity.Parameter != null)))
            {
                State = null;
                QuoteLog = false;
                throw new DbUpdateException("Injected lost database save");
            }
            return ValueTask.FromResult(result);
        }
    }

    // No network transport: the real Strike SDK talks only to this deterministic peer.
    private sealed class StrikePeer : HttpMessageHandler, IHttpClientFactory
    {
        public readonly Guid QuoteId = Guid.NewGuid();
        public Guid LastReadQuote;
        public int Deposits, Quotes, Executions;
        public string? DepositKey, QuoteKey;
        public string QuoteState = "COMPLETED";
        public bool LoseResponse;
        public Func<Task>? OnDeposit;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/v1/deposits")
            {
                Deposits++;
                DepositKey = request.Headers.GetValues("idempotency-key").Single();
                if (OnDeposit != null) await OnDeposit();
                if (LoseResponse) return Json(HttpStatusCode.BadGateway, "{}");
                return Json(HttpStatusCode.Created, $$"""{"id":"{{Guid.NewGuid()}}","state":"PENDING"}""");
            }
            if (request.Method == HttpMethod.Post && path == "/v1/currency-exchange-quotes")
            {
                Quotes++;
                QuoteKey = request.Headers.GetValues("idempotency-key").Single();
                return Quote("NEW");
            }
            if (request.Method == HttpMethod.Patch && path == $"/v1/currency-exchange-quotes/{QuoteId}/execute")
            {
                Executions++;
                return Json(LoseResponse ? HttpStatusCode.BadGateway : HttpStatusCode.Accepted, "{}");
            }
            if (request.Method == HttpMethod.Get && path == $"/v1/currency-exchange-quotes/{QuoteId}")
            {
                LastReadQuote = QuoteId;
                return Quote(QuoteState);
            }
            throw new InvalidOperationException($"Unexpected simulated Strike request: {request.Method} {path}");
        }
        private HttpResponseMessage Quote(string state) => Json(HttpStatusCode.OK,
            JsonSerializer.Serialize(new
            {
                id = QuoteId, state,
                target = new { currency = "BTC", amount = "0.001" },
                conversionRate = new { amount = "0.00001", sourceCurrency = "USD", targetCurrency = "BTC" }
            }));
        private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }
}
