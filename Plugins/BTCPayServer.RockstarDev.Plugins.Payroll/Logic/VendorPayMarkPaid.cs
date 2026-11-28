using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Data.Models;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Services;
using NBitcoin;

namespace BTCPayServer.RockstarDev.Plugins.VendorPay.Logic;

// A payment transaction as the store's Bitcoin node reports it: when it was
// paid (the block time once confirmed, otherwise when the node first saw it)
// and the satoshis each output address received.
public record NodeTransaction(DateTimeOffset? PaidAt, IReadOnlyDictionary<string, long> SatsByAddress)
{
    public static NodeTransaction FromTransaction(Transaction tx, Network network, DateTimeOffset? paidAt)
    {
        var sats = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var output in tx.Outputs)
        {
            var address = output.ScriptPubKey.GetDestinationAddress(network)?.ToString();
            if (address is null)
                continue;
            sats[address] = sats.GetValueOrDefault(address) + output.Value.Satoshi;
        }
        return new NodeTransaction(paidAt, sats);
    }
}

// The node's answer for a txid: the transaction, or a sentence saying why there is none.
public record TransactionLookup(NodeTransaction Transaction, string Failure)
{
    public static TransactionLookup Found(NodeTransaction transaction) => new(transaction, null);
    public static TransactionLookup NotFound(string failure) => new(null, failure);
}

public class MarkPaidResult
{
    // Set when the request was refused; no invoice was changed.
    public string Error { get; init; }
    public bool AmountsRecorded { get; init; }
    public List<string> Warnings { get; } = [];
}

// Mark Paid records an invoice paid outside the Pay Invoices flow. The paid
// date is the transaction's own time when the node has the transaction, else
// the date entered, else now. A txid the node has must pay every selected
// invoice, and the satoshis it sent to each invoice's addresses become BtcPaid,
// as automatic detection records them.
public static class VendorPayMarkPaid
{
    // Allows for clock skew between the browser and the server; further ahead is a mistyped date.
    public static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    // A refusal names this many invoices and counts the rest. A vendor's name has no length limit of its own.
    public const int MaxInvoicesNamed = 5;
    private const int MaxNameLength = 40;

    private static readonly Regex TxIdPattern = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    // Empty input is no date (null) and parses.
    public static bool TryParseDate(string input, out DateTimeOffset? date)
    {
        date = null;
        if (string.IsNullOrWhiteSpace(input))
            return true;
        if (!DateTimeOffset.TryParse(input.Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return false;
        date = parsed;
        return true;
    }

    // Empty input is no txid (null) and parses; otherwise 64 hex digits, returned lowercase.
    public static bool TryParseTxId(string input, out string txId)
    {
        txId = null;
        if (string.IsNullOrWhiteSpace(input))
            return true;
        var trimmed = input.Trim();
        if (!TxIdPattern.IsMatch(trimmed))
            return false;
        txId = trimmed.ToLowerInvariant();
        return true;
    }

    public const string FutureDateError = "The paid date is in the future. No invoice was marked paid.";

    // Apply refuses such a date itself. The controller also asks first, so a mistyped date does not wait on the node.
    public static bool IsInTheFuture(DateTimeOffset? enteredAt, DateTimeOffset now) => enteredAt > now + FutureTolerance;

    // lookup is the node's answer for txId, and null when no txid was given.
    // alreadyRecorded holds the store's other invoices that carry txId, the ones not
    // selected now: an output they share with a selected invoice was counted for them.
    public static MarkPaidResult Apply(IReadOnlyList<PayrollInvoice> invoices, DateTimeOffset? enteredAt, DateTimeOffset now,
        string txId, TransactionLookup lookup, IReadOnlyList<PayrollInvoice> alreadyRecorded = null)
    {
        if (IsInTheFuture(enteredAt, now))
            return new MarkPaidResult { Error = FutureDateError };

        var transaction = txId is null ? null : lookup?.Transaction;
        var satsByInvoice = new Dictionary<string, long>();
        var warnings = new List<string>();
        if (transaction is not null)
        {
            var unpaid = new List<PayrollInvoice>();
            // An address this transaction pays and two invoices hold: the amount sent to it belongs to both.
            var shared = invoices.Concat(alreadyRecorded ?? [])
                .SelectMany(Addresses)
                .Where(a => transaction.SatsByAddress.GetValueOrDefault(a) > 0)
                .GroupBy(a => a, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var anyShared = false;
            foreach (var invoice in invoices)
            {
                var addresses = Addresses(invoice);
                var sats = addresses.Sum(a => transaction.SatsByAddress.GetValueOrDefault(a));
                if (sats <= 0)
                    unpaid.Add(invoice);
                else if (addresses.Any(shared.Contains))
                    anyShared = true;
                else
                    satsByInvoice[invoice.Id] = sats;
            }

            if (unpaid.Count > 0)
                return new MarkPaidResult { Error = $"Transaction {txId} pays nothing to {DescribeSome(unpaid)}. No invoice was marked paid." };
            if (anyShared)
                warnings.Add("Some selected invoices share a payout address with another invoice this transaction pays, " +
                             "so the amount paid to each cannot be told apart and was not recorded for them.");
            if (transaction.PaidAt is null)
                warnings.Add($"Your Bitcoin node did not say when transaction {txId} was made, so {DateSource(enteredAt)} was used as the paid date.");
        }
        else if (txId is not null)
        {
            warnings.Add($"{lookup?.Failure} No amount was read from it, and {DateSource(enteredAt)} was used as the paid date.");
        }

        var paidAt = transaction?.PaidAt ?? enteredAt ?? now;
        foreach (var invoice in invoices)
        {
            invoice.State = VendorPayInvoiceState.Completed;
            invoice.PaidAt = paidAt;
            if (txId is null)
                continue;
            if (satsByInvoice.TryGetValue(invoice.Id, out var sats))
                invoice.BtcPaid = new Money(sats, MoneyUnit.Satoshi).ToString();
            // An amount recorded earlier stays only when it is for this same transaction and the
            // node could not be asked again. One read now and found shared, or one for another
            // transaction, no longer describes the payment.
            else if (transaction is not null || !string.Equals(invoice.TxnId, txId, StringComparison.OrdinalIgnoreCase))
                invoice.BtcPaid = null;
            invoice.TxnId = txId;
        }

        var result = new MarkPaidResult { AmountsRecorded = satsByInvoice.Count > 0 };
        result.Warnings.AddRange(warnings);
        return result;
    }

    private static string[] Addresses(PayrollInvoice invoice) =>
        VendorPayPaidHostedService.InvoiceAddresses(invoice).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string DateSource(DateTimeOffset? enteredAt) => enteredAt is null ? "the current time" : "the date entered";

    // The message is carried to the next page in a cookie, so its length is bounded
    // whatever the selection: a few invoices by name, the rest as a count.
    private static string DescribeSome(IReadOnlyList<PayrollInvoice> invoices)
    {
        var named = string.Join(", ", invoices.Take(MaxInvoicesNamed).Select(Describe));
        return invoices.Count > MaxInvoicesNamed ? $"{named} and {invoices.Count - MaxInvoicesNamed} more" : named;
    }

    private static string Describe(PayrollInvoice invoice)
    {
        var name = invoice.User?.Name;
        if (string.IsNullOrEmpty(name))
            return invoice.Destination;
        if (name.Length > MaxNameLength)
            name = name[..MaxNameLength] + "…";
        return $"{name} ({invoice.Destination})";
    }
}
