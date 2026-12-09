using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.RockstarDev.Plugins.BitcoinStacker.Data;
using BTCPayServer.RockstarDev.Plugins.BitcoinStacker.Data.Models;
using Microsoft.EntityFrameworkCore;
using Strike.Client;
using Strike.Client.CurrencyExchanges;
using Strike.Client.Deposits;
using Strike.Client.Models;

namespace BTCPayServer.RockstarDev.Plugins.BitcoinStacker.Services;

public static class ExchangeOrderExecution
{
    public static async Task<bool> MarkDepositError(PluginDbContext db, DbExchangeOrder order,
        object response, CancellationToken cancellationToken)
    {
        // A manual conversion may have claimed this order while the deposit read was pending.
        // Never replace that submission's state with an error from a stale heartbeat context.
        var changed = await db.ExchangeOrders
            .Where(a => a.Id == order.Id && a.StoreId == order.StoreId &&
                a.State == DbExchangeOrder.States.DepositWaiting)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, DbExchangeOrder.States.Error), cancellationToken) == 1;
        await db.Entry(order).ReloadAsync(cancellationToken);
        if (!changed)
            return false;

        db.AddExchangeOrderLogs(order.Id, DbExchangeOrderLog.Events.Error, response);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static async Task<bool> Claim(PluginDbContext db, DbExchangeOrder order,
        DbExchangeOrder.States submitting, CancellationToken cancellationToken)
    {
        if (order.Amount <= 0 || order.Operation != DbExchangeOrder.Operations.BuyBitcoin ||
            order.State is not (DbExchangeOrder.States.Created or DbExchangeOrder.States.DepositWaiting) ||
            (submitting == DbExchangeOrder.States.DepositSubmitting && order.State != DbExchangeOrder.States.Created))
            return false;

        var originalAmount = db.Entry(order).Property(a => a.Amount).OriginalValue;
        var candidates = db.ExchangeOrders.Where(a => a.Id == order.Id && a.StoreId == order.StoreId &&
            a.State == order.State && a.Amount == originalAmount && a.Operation == order.Operation);

        // Older releases logged intent but left the order eligible after a lost response/save.
        // Such an order cannot safely acquire its first idempotency key after upgrading.
        var priorAttempt = db.ExchangeOrderLogs.Where(l => l.ExchangeOrderId == order.Id &&
            (l.Event == DbExchangeOrderLog.Events.ExecutingExchange ||
             (order.State == DbExchangeOrder.States.Created && l.Event == DbExchangeOrderLog.Events.CreatingDeposit)));
        if (await candidates.Where(_ => priorAttempt.Any())
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, DbExchangeOrder.States.ReviewRequired), cancellationToken) != 0)
        {
            await db.Entry(order).ReloadAsync(cancellationToken);
            return false;
        }

        // This compare-and-set is committed BEFORE any remote operation. Concurrent workers,
        // manual clicks and restarts cannot claim it again, even if the later SaveChanges fails.
        var claimed = await candidates.Where(_ => !priorAttempt.Any())
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, submitting)
                .SetProperty(a => a.Amount, order.Amount), cancellationToken) == 1;
        await db.Entry(order).ReloadAsync(cancellationToken);
        return claimed;
    }

    public static async Task<bool> CreateDeposit(PluginDbContext db, DbExchangeOrder order,
        StrikeClient client, Guid paymentMethodId, CancellationToken cancellationToken)
    {
        if (paymentMethodId == Guid.Empty ||
            !await Claim(db, order, DbExchangeOrder.States.DepositSubmitting, cancellationToken))
            return false;

        var request = new DepositReq
        {
            IdempotencyKey = order.Id,
            PaymentMethodId = paymentMethodId,
            Amount = order.Amount.ToString(CultureInfo.InvariantCulture),
            Fee = FeePolicy.Exclusive
        };
        db.AddExchangeOrderLogs(order.Id, DbExchangeOrderLog.Events.CreatingDeposit, request);
        await db.SaveChangesAsync(cancellationToken);

        var response = await client.Deposits.Create(request);
        if (!response.IsSuccessStatusCode)
        {
            db.AddExchangeOrderLogs(order.Id, DbExchangeOrderLog.Events.Error, response);
            await db.SaveChangesAsync(cancellationToken);
            return false;
        }

        order.DepositId = response.Id.ToString();
        order.State = DbExchangeOrder.States.DepositWaiting;
        db.AddExchangeOrderLogs(order.Id, DbExchangeOrderLog.Events.DepositCreated, response, order.DepositId);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public static async Task<bool> Convert(PluginDbContext db, DbExchangeOrder order,
        StrikeClient client, CancellationToken cancellationToken)
    {
        if (!await Claim(db, order, DbExchangeOrder.States.ConversionSubmitting, cancellationToken))
            return false;

        var request = new CurrencyExchangeQuoteReq
        {
            IdempotencyKey = Guid.NewGuid(),
            Buy = Currency.Btc,
            Sell = Currency.Usd,
            Amount = new MoneyWithFee { Currency = Currency.Usd, Amount = order.Amount, FeePolicy = FeePolicy.Inclusive }
        };
        db.AddExchangeOrderLogs(order.Id, DbExchangeOrderLog.Events.ExecutingExchange, request);
        await db.SaveChangesAsync(cancellationToken);

        var quote = await client.CurrencyExchanges.CreateQuote(request);
        if (!quote.IsSuccessStatusCode)
        {
            db.AddExchangeOrderLogs(order.Id, DbExchangeOrderLog.Events.Error, quote);
            await db.SaveChangesAsync(cancellationToken);
            return false;
        }

        // Retain the quote ID BEFORE execution. Recovery only reads this quote's state.
        db.AddExchangeOrderLogs(order.Id, DbExchangeOrderLog.Events.ExecutingExchange, quote, quote.Id.ToString());
        await db.SaveChangesAsync(cancellationToken);
        var response = await client.CurrencyExchanges.ExecuteQuote(quote.Id);
        db.AddExchangeOrderLogs(order.Id, response.IsSuccessStatusCode
            ? DbExchangeOrderLog.Events.ExchangeExecuted : DbExchangeOrderLog.Events.Error, response);
        await db.SaveChangesAsync(cancellationToken);

        // 202 means accepted, not completed. An ambiguous response can also be reconciled.
        var confirmedState = await RefreshConversion(db, order, client, cancellationToken);
        return response.IsSuccessStatusCode || confirmedState is CurrencyExchangeState.Pending or CurrencyExchangeState.Completed;
    }

    public static async Task<CurrencyExchangeState?> RefreshConversion(PluginDbContext db, DbExchangeOrder order,
        StrikeClient client, CancellationToken cancellationToken)
    {
        if (order.State != DbExchangeOrder.States.ConversionSubmitting)
            return null;
        var quoteId = await db.ExchangeOrderLogs
            .Where(l => l.ExchangeOrderId == order.Id && l.Event == DbExchangeOrderLog.Events.ExecutingExchange && l.Parameter != null)
            .Select(l => l.Parameter).SingleOrDefaultAsync(cancellationToken);
        if (!Guid.TryParse(quoteId, out var id))
            return null;

        var quote = await client.CurrencyExchanges.GetQuote(id);
        if (!quote.IsSuccessStatusCode)
            return null;
        if (quote.State == CurrencyExchangeState.Completed)
        {
            order.TargetAmount = quote.Target.Amount;
            order.ConversionRate = Math.Round(1 / quote.ConversionRate.Amount, 2);
            order.State = DbExchangeOrder.States.Completed;
        }
        else if (quote.State == CurrencyExchangeState.Failed)
            order.State = DbExchangeOrder.States.Error;
        else
            return quote.State;
        await db.SaveChangesAsync(cancellationToken);
        return quote.State;
    }
}
