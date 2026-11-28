using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Logic;
using Microsoft.Extensions.Logging;
using NBitcoin;
using NBitcoin.RPC;

namespace BTCPayServer.RockstarDev.Plugins.VendorPay.Services;

// Reads a payment transaction from the server's own Bitcoin node, through
// NBXplorer's RPC proxy: getrawtransaction and getmempoolentry are on its
// whitelist, so this works without exposing the node's RPC. No third party is
// asked. Without txindex the node has a transaction only while it is unconfirmed.
public class VendorPayTransactionLookup(
    ExplorerClientProvider explorerClientProvider,
    BTCPayNetworkProvider networkProvider,
    ILogger<VendorPayTransactionLookup> logger)
{
    // The RPC client NBXplorer's client exposes uses an HTTP client with no timeout, and
    // Mark Paid waits on this lookup, so a node that accepts the call and stalls is given up on.
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public Task<TransactionLookup> FindAsync(string txId, CancellationToken cancellationToken)
    {
        var network = networkProvider.GetNetwork<BTCPayNetwork>(VendorPayPluginConst.BTC_CRYPTOCODE);
        var rpc = network is null ? null : explorerClientProvider.GetExplorerClient(network)?.RPCClient;
        if (rpc is null)
            return Task.FromResult(TransactionLookup.NotFound($"Transaction {txId} could not be looked up: this server has no Bitcoin node."));
        return FindAsync(rpc, network.NBitcoinNetwork, txId, Timeout, logger, cancellationToken);
    }

    // Never throws for anything the node or the connection does: every such failure is a
    // NotFound whose sentence the user reads, and its detail goes to the log, because the
    // exception text can name internal hosts. Only the caller's own cancellation propagates.
    public static async Task<TransactionLookup> FindAsync(RPCClient rpc, Network network, string txId, TimeSpan timeout, ILogger logger,
        CancellationToken cancellationToken)
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeLimit.CancelAfter(timeout);
        try
        {
            var id = uint256.Parse(txId);
            var info = await rpc.GetRawTransactionInfoAsync(id, timeLimit.Token);
            var paidAt = info.BlockTime;
            if (paidAt is null && info.BlockHash is null)
                paidAt = await MempoolTime(rpc, id, logger, timeLimit.Token, cancellationToken);

            return TransactionLookup.Found(NodeTransaction.FromTransaction(info.Transaction, network, paidAt));
        }
        catch (RPCException ex) when (ex.RPCCode == RPCErrorCode.RPC_INVALID_ADDRESS_OR_KEY)
        {
            // Expected on a node without txindex, so not a warning; logged because Mark Paid then records the txid unchecked.
            logger.LogInformation("Vendor Pay: the Bitcoin node does not have transaction {TxId} ({Reason})", txId, ex.Message);
            return TransactionLookup.NotFound(
                $"Your Bitcoin node does not have transaction {txId}. It has an unconfirmed transaction while it is in its mempool, " +
                "and a confirmed one only if it runs with txindex=1.");
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
        {
            if (timeLimit.IsCancellationRequested)
            {
                logger.LogWarning("Vendor Pay: the Bitcoin node did not answer for transaction {TxId} within {Seconds} seconds", txId, timeout.TotalSeconds);
                return TransactionLookup.NotFound($"Your Bitcoin node did not answer in time, so transaction {txId} could not be looked up.");
            }

            logger.LogWarning(ex, "Vendor Pay: looking up transaction {TxId} on the Bitcoin node failed", txId);
            return TransactionLookup.NotFound($"Transaction {txId} could not be looked up on your Bitcoin node. The server log has the reason.");
        }
    }

    // When the node first saw an unconfirmed transaction. Only "time" is read:
    // RPCClient.GetMempoolEntryAsync parses every field, and fails when a Bitcoin
    // Core release renames one. Null when the node cannot say or does not answer in
    // time; VendorPayMarkPaid.Apply reports that and falls back to the date entered,
    // and the amounts already read are kept.
    private static async Task<DateTimeOffset?> MempoolTime(RPCClient rpc, uint256 txId, ILogger logger, CancellationToken timeLimit,
        CancellationToken cancellationToken)
    {
        try
        {
            var request = new RPCRequest(RPCOperations.getmempoolentry, new object[] { txId }) { ThrowIfRPCError = false };
            var response = await rpc.SendCommandAsync(request, timeLimit);
            var time = response.Error is null ? response.Result?["time"] : null;
            return time is null ? null : Utils.UnixTimeToDateTime((long)time);
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Vendor Pay: reading the mempool entry of transaction {TxId} failed", txId);
            return null;
        }
    }

    // The request was aborted: the one failure left to the caller, which ASP.NET answers without an error.
    private static bool IsCallerCancellation(Exception ex, CancellationToken cancellationToken) =>
        ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
}
