using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using NBitcoin.RPC;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Tests;

// Unit coverage for the node lookup behind Mark Paid, against a local JSON-RPC
// endpoint standing in for NBXplorer's RPC proxy. It covers what the regtest
// stack cannot: a confirmed transaction on a node with txindex, a node that
// fails, and a node that never answers.
public class VendorPayTransactionLookupTests
{
    private const string Dest = "bcrt1qzyzvsqjqn9xzzdgcqhp8c2k9fm5x2napw00v9d";
    private const long BlockTime = 1793378527; // 2026-10-30T16:42:07Z
    private const long MempoolTime = 1793379000;

    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private static readonly Transaction Payment = BuildPayment();
    private static readonly string TxId = Payment.GetHash().ToString();

    private static Transaction BuildPayment()
    {
        var tx = Network.RegTest.CreateTransaction();
        tx.Inputs.Add(new OutPoint(uint256.One, 0));
        tx.Outputs.Add(Money.Satoshis(123_456), BitcoinAddress.Create(Dest, Network.RegTest));
        return tx;
    }

    // getrawtransaction's verbose answer, with the block fields only when confirmed.
    private static (int, string) RawTransaction(bool confirmed)
    {
        var result = new JObject
        {
            ["hex"] = Payment.ToHex(),
            ["txid"] = TxId,
            ["hash"] = Payment.GetWitHash().ToString(),
            ["size"] = Payment.GetSerializedSize(),
            ["vsize"] = Payment.GetVirtualSize(),
            ["version"] = Payment.Version,
            ["locktime"] = 0
        };
        if (confirmed)
        {
            result["blockhash"] = uint256.One.ToString();
            result["confirmations"] = 3000;
            result["time"] = BlockTime;
            result["blocktime"] = BlockTime;
        }

        return Result(result);
    }

    private static (int, string) Result(JToken result) =>
        (200, new JObject { ["result"] = result, ["error"] = null, ["id"] = 1 }.ToString());

    private static (int, string) Error(int code, string message) =>
        (500, new JObject { ["result"] = null, ["error"] = new JObject { ["code"] = code, ["message"] = message }, ["id"] = 1 }.ToString());

    private static Task<RockstarDev.Plugins.VendorPay.Logic.TransactionLookup> Find(StubNode node, TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        VendorPayTransactionLookup.FindAsync(node.Client(), Network.RegTest, TxId, timeout, NullLogger.Instance, cancellationToken);

    [Fact]
    public async Task ConfirmedTransaction_IsDatedByItsBlock_WithoutAskingTheMempool()
    {
        await using var node = new StubNode(method => method == "getrawtransaction" ? RawTransaction(confirmed: true) : Error(-5, "not in mempool"));

        var lookup = await Find(node, Generous);

        Assert.Null(lookup.Failure);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(BlockTime), lookup.Transaction.PaidAt);
        Assert.Equal(123_456, lookup.Transaction.SatsByAddress[Dest]);
        Assert.Equal(["getrawtransaction"], node.Methods);
    }

    [Fact]
    public async Task UnconfirmedTransaction_IsDatedByWhenTheNodeFirstSawIt()
    {
        await using var node = new StubNode(method => method == "getrawtransaction"
            ? RawTransaction(confirmed: false)
            : Result(new JObject { ["vsize"] = 110, ["time"] = MempoolTime, ["a-field-a-later-release-adds"] = "x" }));

        var lookup = await Find(node, Generous);

        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(MempoolTime), lookup.Transaction.PaidAt);
        Assert.Equal(123_456, lookup.Transaction.SatsByAddress[Dest]);
        Assert.Equal(["getrawtransaction", "getmempoolentry"], node.Methods);
    }

    [Fact]
    public async Task UnconfirmedTransaction_WhoseMempoolEntryIsGone_IsFoundWithoutATime()
    {
        await using var node = new StubNode(method => method == "getrawtransaction"
            ? RawTransaction(confirmed: false)
            : Error(-5, "Transaction not in mempool"));

        var lookup = await Find(node, Generous);

        Assert.Null(lookup.Failure);
        Assert.Null(lookup.Transaction.PaidAt);
        Assert.Equal(123_456, lookup.Transaction.SatsByAddress[Dest]);
    }

    [Fact]
    public async Task TransactionTheNodeLacks_IsNotFound_AndSaysWhy()
    {
        await using var node = new StubNode(_ => Error(-5, "No such mempool transaction. Use -txindex or provide a block hash."));
        var log = new RecordingLogger();

        var lookup = await VendorPayTransactionLookup.FindAsync(node.Client(), Network.RegTest, TxId, Generous, log, CancellationToken.None);

        Assert.Null(lookup.Transaction);
        Assert.Contains($"does not have transaction {TxId}", lookup.Failure);
        Assert.Contains("txindex=1", lookup.Failure);
        // The txid is then recorded unchecked, so the server log says the node was asked and did not have it.
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains(TxId, entry.Message);
        Assert.Contains("Use -txindex", entry.Message);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    // What the node or the connection said goes to the log: it can name internal hosts.
    [Fact]
    public async Task NodeFailure_IsNotFound_WithoutTheNodesOwnWords()
    {
        await using var node = new StubNode(_ => Error(-28, "Loading block index on internal-host:43782"));

        var lookup = await Find(node, Generous);

        Assert.Null(lookup.Transaction);
        Assert.Contains("could not be looked up", lookup.Failure);
        Assert.DoesNotContain("internal-host", lookup.Failure);
    }

    [Fact]
    public async Task NodeThatCannotBeReached_IsNotFound()
    {
        var node = new StubNode(_ => null);
        var client = node.Client();
        await node.DisposeAsync();

        var lookup = await VendorPayTransactionLookup.FindAsync(client, Network.RegTest, TxId, Generous, NullLogger.Instance, CancellationToken.None);

        Assert.Null(lookup.Transaction);
        Assert.Contains("could not be looked up", lookup.Failure);
        Assert.DoesNotContain("127.0.0.1", lookup.Failure);
    }

    // The RPC client's HTTP client has no timeout, so the lookup brings its own.
    [Fact]
    public async Task NodeThatNeverAnswers_IsGivenUpOn()
    {
        await using var node = new StubNode(_ => null);

        var lookup = await Find(node, TimeSpan.FromMilliseconds(300)).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Null(lookup.Transaction);
        Assert.Contains("did not answer in time", lookup.Failure);
    }

    // The amounts are already read when the mempool question stalls, so they are kept.
    [Fact]
    public async Task MempoolQuestionThatNeverAnswers_KeepsTheTransaction_WithoutATime()
    {
        await using var node = new StubNode(method => method == "getrawtransaction" ? RawTransaction(confirmed: false) : null);

        var lookup = await Find(node, TimeSpan.FromSeconds(5)).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Null(lookup.Failure);
        Assert.Null(lookup.Transaction.PaidAt);
        Assert.Equal(123_456, lookup.Transaction.SatsByAddress[Dest]);
    }

    // An aborted request is the caller's to end; it must not become "the node does not have it".
    [Fact]
    public async Task CallerCancellation_Propagates()
    {
        await using var node = new StubNode(_ => null);
        using var aborted = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Find(node, Generous, aborted.Token).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
    }

    // Answers each JSON-RPC method with the canned reply given; a null reply leaves the request unanswered.
    private sealed class StubNode : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly Task _loop;
        private readonly Uri _address;

        public List<string> Methods { get; } = [];

        public StubNode(Func<string, (int Status, string Body)?> reply)
        {
            // HttpListener cannot ask for a free port, so one is probed for and then bound.
            // Another process can take it in between; then the next one is tried.
            for (var attempt = 0; ; attempt++)
            {
                using (var probe = new TcpListener(IPAddress.Loopback, 0))
                {
                    probe.Start();
                    _address = new Uri($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/");
                }

                _listener = new HttpListener();
                _listener.Prefixes.Add(_address.ToString());
                try
                {
                    _listener.Start();
                    break;
                }
                catch (HttpListenerException) when (attempt < 5)
                {
                    _listener.Close();
                }
            }

            _loop = Task.Run(async () =>
            {
                while (true)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await _listener.GetContextAsync();
                    }
                    catch (Exception)
                    {
                        return; // stopped
                    }

                    using var reader = new StreamReader(context.Request.InputStream);
                    var method = (string)JObject.Parse(await reader.ReadToEndAsync())["method"]!;
                    Methods.Add(method);
                    if (reply(method) is not { } answer)
                        continue;
                    var bytes = Encoding.UTF8.GetBytes(answer.Body);
                    context.Response.StatusCode = answer.Status;
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            });
        }

        public RPCClient Client() => new(new NetworkCredential("user", "password"), _address, Network.RegTest);

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            _listener.Close();
            await _loop;
        }
    }
}
