using System;
using System.Collections.Generic;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Data.Models;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Logic;
using NBitcoin;
using Xunit;

namespace BTCPayServer.Plugins.Tests;

// Unit coverage for Mark Paid's date and transaction handling: which paid date
// wins, what a transaction found on the node records, and that a refused
// request leaves every selected invoice as it was.
public class VendorPayMarkPaidTests
{
    private const string DestA = "bcrt1qzyzvsqjqn9xzzdgcqhp8c2k9fm5x2napw00v9d";
    private const string DestB = "bcrt1qs758ursh4q9z627kt3pp5yysm78ddny6txaqgw";
    private const string DestC = "bcrt1qne099wszrhzg4ungad0hnwgjm60euwmzfnxv3h";
    private const string TxId = "4a5e1e4baab89f3a32518a88c31bc87f618f76673e2cc77ab2127b7afdeda33b";

    private static readonly DateTimeOffset Now = new(2026, 11, 3, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Entered = new(2026, 10, 30, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset BlockTime = new(2026, 10, 30, 16, 42, 7, TimeSpan.Zero);

    private static PayrollInvoice Invoice(string id, string dest, string? extras = null)
        => new()
        {
            Id = id,
            Destination = dest,
            ExtraAddresses = extras,
            State = VendorPayInvoiceState.AwaitingApproval,
            User = new PayrollUser { Name = $"Vendor {id}" }
        };

    private static TransactionLookup Found(DateTimeOffset? paidAt, params (string Address, long Sats)[] outputs)
    {
        var sats = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (address, value) in outputs)
            sats[address] = sats.GetValueOrDefault(address) + value;
        return TransactionLookup.Found(new NodeTransaction(paidAt, sats));
    }

    [Fact]
    public void TryParseDate_EmptyIsNoDate()
    {
        Assert.True(VendorPayMarkPaid.TryParseDate("  ", out var date));
        Assert.Null(date);
    }

    [Fact]
    public void TryParseDate_ReadsFlatpickrUtcFormat()
    {
        Assert.True(VendorPayMarkPaid.TryParseDate("2026-10-30T15:00:00.000Z", out var date));
        Assert.Equal(Entered, date);
        Assert.Equal(TimeSpan.Zero, date!.Value.Offset);
    }

    [Fact]
    public void TryParseDate_RejectsGarbage()
    {
        Assert.False(VendorPayMarkPaid.TryParseDate("last tuesday", out _));
    }

    [Fact]
    public void TryParseTxId_NormalizesToLowercase()
    {
        Assert.True(VendorPayMarkPaid.TryParseTxId($" {TxId.ToUpperInvariant()} ", out var txId));
        Assert.Equal(TxId, txId);
        Assert.True(VendorPayMarkPaid.TryParseTxId("", out var none));
        Assert.Null(none);
    }

    [Theory]
    [InlineData("4a5e1e4baab89f3a32518a88c31bc87f618f76673e2cc77ab2127b7afdeda33")]
    [InlineData("4a5e1e4baab89f3a32518a88c31bc87f618f76673e2cc77ab2127b7afdeda33bb")]
    [InlineData("zz5e1e4baab89f3a32518a88c31bc87f618f76673e2cc77ab2127b7afdeda33b")]
    public void TryParseTxId_RejectsWhatIsNotATxId(string input)
    {
        Assert.False(VendorPayMarkPaid.TryParseTxId(input, out _));
    }

    [Fact]
    public void NoTxId_UsesEnteredDate_AndKeepsExistingPaymentFields()
    {
        var invoice = Invoice("i1", DestA);
        invoice.TxnId = "earlier";
        invoice.BtcPaid = "0.001";

        var result = VendorPayMarkPaid.Apply([invoice], Entered, Now, null, null);

        Assert.Null(result.Error);
        Assert.Empty(result.Warnings);
        Assert.Equal(VendorPayInvoiceState.Completed, invoice.State);
        Assert.Equal(Entered, invoice.PaidAt);
        Assert.Equal("earlier", invoice.TxnId);
        Assert.Equal("0.001", invoice.BtcPaid);
    }

    [Fact]
    public void NoTxId_NoDate_UsesNow()
    {
        var invoice = Invoice("i1", DestA);
        VendorPayMarkPaid.Apply([invoice], null, Now, null, null);
        Assert.Equal(Now, invoice.PaidAt);
    }

    [Fact]
    public void FutureDate_IsRefused_AndChangesNothing()
    {
        var invoice = Invoice("i1", DestA);
        var result = VendorPayMarkPaid.Apply([invoice], Now.AddDays(1), Now, null, null);

        Assert.NotNull(result.Error);
        Assert.Equal(VendorPayInvoiceState.AwaitingApproval, invoice.State);
        Assert.Null(invoice.PaidAt);
    }

    [Fact]
    public void FoundTransaction_RecordsItsAmountAndTime_OverTheEnteredDate()
    {
        var invoice = Invoice("i1", DestA);
        var lookup = Found(BlockTime, (DestA, 123_456), (DestB, 999_000));

        var result = VendorPayMarkPaid.Apply([invoice], Entered, Now, TxId, lookup);

        Assert.Null(result.Error);
        Assert.Empty(result.Warnings);
        Assert.True(result.AmountsRecorded);
        Assert.Equal(BlockTime, invoice.PaidAt);
        Assert.Equal(TxId, invoice.TxnId);
        Assert.Equal(new Money(123_456, MoneyUnit.Satoshi).ToString(), invoice.BtcPaid);
    }

    [Fact]
    public void FoundTransaction_BatchPayout_RecordsEachInvoicesOwnAmount()
    {
        var a = Invoice("a", DestA);
        var b = Invoice("b", DestB);
        var lookup = Found(BlockTime, (DestA, 10_000), (DestB, 20_000), (DestC, 5_000_000));

        VendorPayMarkPaid.Apply([a, b], null, Now, TxId, lookup);

        Assert.Equal(new Money(10_000, MoneyUnit.Satoshi).ToString(), a.BtcPaid);
        Assert.Equal(new Money(20_000, MoneyUnit.Satoshi).ToString(), b.BtcPaid);
        Assert.Equal(TxId, a.TxnId);
        Assert.Equal(TxId, b.TxnId);
    }

    [Fact]
    public void FoundTransaction_StonewallSplit_SumsDestinationAndExtras()
    {
        var invoice = Invoice("i1", DestA, extras: DestB);
        var lookup = Found(BlockTime, (DestA, 7_000), (DestB, 3_000));

        VendorPayMarkPaid.Apply([invoice], null, Now, TxId, lookup);

        Assert.Equal(new Money(10_000, MoneyUnit.Satoshi).ToString(), invoice.BtcPaid);
    }

    [Fact]
    public void FoundTransaction_ThatDoesNotPayAnInvoice_IsRefused_AndChangesNothing()
    {
        var paid = Invoice("paid", DestA);
        var other = Invoice("other", DestB);
        var lookup = Found(BlockTime, (DestA, 10_000));

        var result = VendorPayMarkPaid.Apply([paid, other], null, Now, TxId, lookup);

        Assert.NotNull(result.Error);
        Assert.Contains("Vendor other", result.Error);
        Assert.DoesNotContain("Vendor paid", result.Error);
        foreach (var invoice in new[] { paid, other })
        {
            Assert.Equal(VendorPayInvoiceState.AwaitingApproval, invoice.State);
            Assert.Null(invoice.PaidAt);
            Assert.Null(invoice.TxnId);
            Assert.Null(invoice.BtcPaid);
        }
    }

    [Fact]
    public void FoundTransaction_SharedAddress_RecordsNoAmountForThoseInvoices()
    {
        var first = Invoice("first", DestA);
        var second = Invoice("second", DestA);
        var separate = Invoice("separate", DestB);
        var lookup = Found(BlockTime, (DestA, 30_000), (DestB, 5_000));

        var result = VendorPayMarkPaid.Apply([first, second, separate], null, Now, TxId, lookup);

        Assert.Null(result.Error);
        Assert.Single(result.Warnings);
        Assert.Null(first.BtcPaid);
        Assert.Null(second.BtcPaid);
        Assert.Equal(new Money(5_000, MoneyUnit.Satoshi).ToString(), separate.BtcPaid);
        Assert.All(new[] { first, second, separate }, i => Assert.Equal(TxId, i.TxnId));
    }

    // Two invoices to one address, marked one at a time: the second must not be given
    // the whole output the first was already given.
    [Fact]
    public void FoundTransaction_AddressSharedWithAnInvoiceAlreadyRecordedForIt_RecordsNoAmount()
    {
        var earlier = Invoice("earlier", DestA);
        earlier.State = VendorPayInvoiceState.Completed;
        earlier.TxnId = TxId;
        earlier.BtcPaid = new Money(30_000, MoneyUnit.Satoshi).ToString();
        var later = Invoice("later", DestA);
        var separate = Invoice("separate", DestB);
        var lookup = Found(BlockTime, (DestA, 30_000), (DestB, 5_000));

        var result = VendorPayMarkPaid.Apply([later, separate], null, Now, TxId, lookup, alreadyRecorded: [earlier]);

        Assert.Null(result.Error);
        Assert.Single(result.Warnings);
        Assert.Equal(TxId, later.TxnId);
        Assert.Null(later.BtcPaid);
        Assert.Equal(new Money(5_000, MoneyUnit.Satoshi).ToString(), separate.BtcPaid);
        Assert.Equal(new Money(30_000, MoneyUnit.Satoshi).ToString(), earlier.BtcPaid);
    }

    // Two invoices list the same Stonewall extra address, but the transaction sends
    // nothing to it: each invoice's own output is still its own, so both amounts are recorded.
    [Fact]
    public void FoundTransaction_SharedAddressItDoesNotPay_StillRecordsEachAmount()
    {
        var earlier = Invoice("earlier", DestA, extras: DestC);
        earlier.State = VendorPayInvoiceState.Completed;
        earlier.TxnId = TxId;
        var first = Invoice("first", DestB, extras: DestC);
        var lookup = Found(BlockTime, (DestA, 30_000), (DestB, 5_000));

        var result = VendorPayMarkPaid.Apply([first], null, Now, TxId, lookup, alreadyRecorded: [earlier]);

        Assert.Empty(result.Warnings);
        Assert.Equal(new Money(5_000, MoneyUnit.Satoshi).ToString(), first.BtcPaid);
    }

    // An amount recorded for the invoice alone, then the same transaction read again with
    // a second invoice on the same address selected: the earlier amount is no longer known to be its own.
    [Fact]
    public void FoundTransaction_SharedAddress_DropsAnAmountRecordedBeforeTheSharingWasSeen()
    {
        var first = Invoice("first", DestA);
        first.TxnId = TxId;
        first.BtcPaid = new Money(30_000, MoneyUnit.Satoshi).ToString();
        var second = Invoice("second", DestA);

        VendorPayMarkPaid.Apply([first, second], null, Now, TxId, Found(BlockTime, (DestA, 30_000)));

        Assert.Null(first.BtcPaid);
        Assert.Null(second.BtcPaid);
    }

    // A transaction found on the node replaces what an earlier one recorded.
    [Fact]
    public void FoundTransaction_ReplacesTheRecordOfAnotherTransaction()
    {
        var invoice = Invoice("i1", DestA);
        invoice.TxnId = new string('a', 64);
        invoice.BtcPaid = "0.5";

        VendorPayMarkPaid.Apply([invoice], null, Now, TxId, Found(BlockTime, (DestA, 10_000)));

        Assert.Equal(TxId, invoice.TxnId);
        Assert.Equal(new Money(10_000, MoneyUnit.Satoshi).ToString(), invoice.BtcPaid);
    }

    [Fact]
    public void FoundTransaction_WithoutTime_UsesEnteredDate_AndWarns()
    {
        var invoice = Invoice("i1", DestA);
        var result = VendorPayMarkPaid.Apply([invoice], Entered, Now, TxId, Found(null, (DestA, 10_000)));

        Assert.Equal(Entered, invoice.PaidAt);
        Assert.NotNull(invoice.BtcPaid);
        Assert.Contains(result.Warnings, w => w.Contains("the date entered"));
    }

    [Fact]
    public void TransactionNotFound_RecordsTxId_WithoutAmount_AndWarns()
    {
        var invoice = Invoice("i1", DestA);
        invoice.BtcPaid = "0.5";
        var lookup = TransactionLookup.NotFound("Your Bitcoin node does not have it.");

        var result = VendorPayMarkPaid.Apply([invoice], Entered, Now, TxId, lookup);

        Assert.Null(result.Error);
        Assert.False(result.AmountsRecorded);
        Assert.Equal(VendorPayInvoiceState.Completed, invoice.State);
        Assert.Equal(Entered, invoice.PaidAt);
        Assert.Equal(TxId, invoice.TxnId);
        Assert.Null(invoice.BtcPaid);
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("Your Bitcoin node does not have it.", warning);
        Assert.Contains("the date entered", warning);
    }

    // An invoice detection completed, re-marked with its own txid to correct the date
    // on a node that no longer has the transaction: the amount recorded for that same
    // transaction is still true and stays.
    [Fact]
    public void TransactionNotFound_SameTxIdAsRecorded_KeepsTheAmount()
    {
        var invoice = Invoice("i1", DestA);
        invoice.State = VendorPayInvoiceState.Completed;
        invoice.TxnId = TxId;
        invoice.BtcPaid = "0.01";
        invoice.PaidAt = Now;

        var result = VendorPayMarkPaid.Apply([invoice], Entered, Now, TxId, TransactionLookup.NotFound("Your Bitcoin node does not have it."));

        Assert.Null(result.Error);
        Assert.Equal(Entered, invoice.PaidAt);
        Assert.Equal(TxId, invoice.TxnId);
        Assert.Equal("0.01", invoice.BtcPaid);
    }

    // The refusal travels in a cookie, so it names a few invoices and counts the rest.
    [Fact]
    public void FoundTransaction_ThatPaysNoneOfManyInvoices_NamesAFew_AndCountsTheRest()
    {
        var invoices = new List<PayrollInvoice>();
        for (var i = 0; i < 200; i++)
            invoices.Add(Invoice($"n{i}", DestB));
        // A vendor's name has no length limit of its own.
        invoices[1].User.Name = new string('x', 300);

        var result = VendorPayMarkPaid.Apply(invoices, null, Now, TxId, Found(BlockTime, (DestA, 10_000)));

        Assert.NotNull(result.Error);
        Assert.Contains("Vendor n0 ", result.Error);
        Assert.DoesNotContain("Vendor n199", result.Error);
        Assert.DoesNotContain(new string('x', 41), result.Error);
        Assert.Contains($"and {200 - VendorPayMarkPaid.MaxInvoicesNamed} more", result.Error);
        Assert.True(result.Error.Length < 600, $"The refusal is {result.Error.Length} characters long.");
        Assert.All(invoices, i => Assert.Equal(VendorPayInvoiceState.AwaitingApproval, i.State));
    }

    [Fact]
    public void TransactionNotFound_NoDate_SaysTheCurrentTimeWasUsed()
    {
        var invoice = Invoice("i1", DestA);
        var result = VendorPayMarkPaid.Apply([invoice], null, Now, TxId, TransactionLookup.NotFound("Not on the node."));

        Assert.Equal(Now, invoice.PaidAt);
        Assert.Contains("the current time", Assert.Single(result.Warnings));
    }

    [Fact]
    public void NodeTransaction_SumsOutputsPerAddress_AndSkipsDataOutputs()
    {
        var network = Network.RegTest;
        var tx = network.CreateTransaction();
        tx.Outputs.Add(Money.Satoshis(1_000), BitcoinAddress.Create(DestA, network));
        tx.Outputs.Add(Money.Satoshis(2_500), BitcoinAddress.Create(DestA, network));
        tx.Outputs.Add(Money.Satoshis(4_000), BitcoinAddress.Create(DestB, network));
        tx.Outputs.Add(Money.Zero, TxNullDataTemplate.Instance.GenerateScriptPubKey(new byte[] { 1, 2, 3 }));

        var node = NodeTransaction.FromTransaction(tx, network, BlockTime);

        Assert.Equal(2, node.SatsByAddress.Count);
        Assert.Equal(3_500, node.SatsByAddress[DestA]);
        Assert.Equal(3_500, node.SatsByAddress[DestA.ToUpperInvariant()]);
        Assert.Equal(4_000, node.SatsByAddress[DestB]);
        Assert.Equal(BlockTime, node.PaidAt);
    }
}
