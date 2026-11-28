using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Controllers;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Rating;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Data;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Data.Models;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Logic;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Security;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Services;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Services.Helpers;
using BTCPayServer.RockstarDev.Plugins.VendorPay.ViewModels;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Labels;
using BTCPayServer.Services.Rates;
using BTCPayServer.Services.Wallets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using BTCPayServer.Plugins.Wallets;

namespace BTCPayServer.RockstarDev.Plugins.VendorPay.Controllers;

[Route("~/plugins/{storeId}/vendorpay/", Order = 0)]
[Route("~/plugins/{storeId}/payroll/", Order = 1)]
[Authorize(Policy = VendorPayPermissions.InvoicesView, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class VendorPayInvoiceController(
    PluginDbContextFactory pluginDbContextFactory,
    DefaultRulesCollection defaultRulesCollection,
    RateFetcher rateFetcher,
    BTCPayNetworkProvider networkProvider,
    UserManager<ApplicationUser> userManager,
    ISettingsRepository settingsRepository,
    EmailService emailService,
    StoreLabelRepository storeLabelRepository,
    VendorPayInvoiceUploadHelper payrollInvoiceUploadHelper,
    InvoicesDownloadHelper invoicesDownloadHelper,
    BTCPayWalletProvider walletProvider,
    PaymentMethodHandlerDictionary paymentMethodHandlers,
    VendorPayTransactionLookup transactionLookup)
    : Controller
{
    private StoreData CurrentStore => HttpContext.GetStoreData();

    [HttpGet("list")]
    public async Task<IActionResult> List(string storeId, bool all, string searchTerm = null, string statusFilter = null, string labelFilter = null)
    {
        await using var ctx = pluginDbContextFactory.CreateContext();
        var query = ctx.PayrollInvoices
            .Include(data => data.User)
            .Where(p => p.User.StoreId == storeId && !p.IsArchived);

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            var search = searchTerm.Trim().ToLower();
            query = query.Where(p =>
                p.Destination.ToLower().Contains(search) ||
                (p.PurchaseOrder != null && p.PurchaseOrder.ToLower().Contains(search)) ||
                (p.Description != null && p.Description.ToLower().Contains(search)) ||
                p.User.Name.ToLower().Contains(search) ||
                p.User.Email.ToLower().Contains(search));
        }

        string normalizedStatusFilter = null;
        if (!string.IsNullOrWhiteSpace(statusFilter)
            && Enum.TryParse<VendorPayInvoiceState>(statusFilter, ignoreCase: true, out var parsedStatus)
            && Enum.IsDefined(typeof(VendorPayInvoiceState), parsedStatus))
        {
            query = query.Where(p => p.State == parsedStatus);
            normalizedStatusFilter = parsedStatus.ToString();
        }

        var payrollInvoices = await query.OrderByDescending(data => data.CreatedAt).ToListAsync();

        if (!all)
            payrollInvoices = payrollInvoices.Where(a => a.User.State == VendorPayUserState.Active || a.User.State == VendorPayUserState.OneTime).ToList();

        // triggering saving of admin user id if needed
        var adminset = await settingsRepository.GetSettingAsync<VendorPayPluginSettings>();
        adminset ??= new VendorPayPluginSettings();
        if (adminset.AdminAppUserId is null)
        {
            adminset.AdminAppUserId = userManager.GetUserId(User);
            await settingsRepository.UpdateSetting(adminset);
        }

        var settings = await ctx.GetSettingAsync(storeId);

        var invoiceUserIds = payrollInvoices.Select(i => i.UserId).Distinct().ToArray();
        var userLabels = await storeLabelRepository.GetStoreLabelsForObjects(storeId, VendorPayPluginConst.LabelType, invoiceUserIds);

        var labelToUserIds = userLabels.SelectMany(kv => kv.Value.Select(l => (Label: l.Label, Color: l.Color, UserId: kv.Key)))
            .GroupBy(x => x.Label, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => x.UserId).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);

        var invoiceCountByUser = VendorPayLabelCounts.CountInvoicesByUser(payrollInvoices, i => i.UserId);

        var allLabels = labelToUserIds.Select(kv => (
                Label: kv.Key,
                Color: userLabels.Where(u => kv.Value.Contains(u.Key))
                    .SelectMany(u => u.Value)
                    .FirstOrDefault(l => l.Label.Equals(kv.Key, StringComparison.OrdinalIgnoreCase)).Color,
                Count: VendorPayLabelCounts.LabelCount(kv.Value, invoiceCountByUser)
            ))
            .Where(l => l.Count > 0).OrderBy(l => l.Label).ToArray();

        if (!string.IsNullOrWhiteSpace(labelFilter) && labelToUserIds.ContainsKey(labelFilter))
        {
            var allowedUserIds = new HashSet<string>(labelToUserIds[labelFilter]);
            payrollInvoices = payrollInvoices.Where(i => allowedUserIds.Contains(i.UserId)).ToList();
        }

        var model = new VendorPayInvoiceListViewModel
        {
            All = all,
            LabelUserIds = labelToUserIds,
            AllLabels = allLabels,
            SearchTerm = searchTerm,
            StatusFilter = normalizedStatusFilter,
            LabelFilter = labelFilter,
            PurchaseOrdersRequired = settings.PurchaseOrdersRequired,
            VendorPayInvoices = payrollInvoices.Select(tuple => new VendorPayInvoiceViewModel
            {
                CreatedAt = tuple.CreatedAt,
                Id = tuple.Id,
                UserId = tuple.UserId,
                Name = tuple.User.Name,
                Email = tuple.User.Email,
                Destination = tuple.Destination,
                ExtraAddresses = tuple.ExtraAddresses,
                Amount = tuple.Amount,
                Currency = tuple.Currency,
                State = tuple.State,
                TxnId = tuple.TxnId,
                PurchaseOrder = tuple.PurchaseOrder,
                ExtraInvoiceFiles = tuple.ExtraFilenames,
                Description = tuple.Description,
                InvoiceUrl = tuple.InvoiceFilename,
                PaidAt = tuple.PaidAt,
                AdminNote = tuple.AdminNote
            }).ToList()
        };
        return View(model);
    }

    [HttpPost]
    [Authorize(Policy = VendorPayPermissions.InvoicesManage, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> MassAction(string command, string[] selectedItems, string markPaidDate = null, string markPaidTxId = null)
    {
        if (selectedItems.Length == 0)
            return NotSupported("No invoice has been selected");

        // Mark Paid loads the invoices itself, after its node lookup.
        if (command == "markpaid")
            return await markPaid(selectedItems, markPaidDate, markPaidTxId);

        var ctx = pluginDbContextFactory.CreateContext();
        var invoices = await ctx.PayrollInvoices
            .Include(a => a.User)
            .Where(a => selectedItems.Contains(a.Id) && a.User.StoreId == CurrentStore.Id)
            .ToListAsync();

        switch (command)
        {
            case "emailconfirmation":
                await emailService.SendSuccessfulInvoicePaymentEmail(invoices);
                TempData.SetStatusMessageModel(new StatusMessageModel
                {
                    Message = "Email Notifications executed on selected invoices per existing settings",
                    Severity = StatusMessageModel.StatusSeverity.Success
                });
                break;

            case "payinvoices":
                return await payInvoices(selectedItems);

            case "download":
                var invoicesWithFile = invoices.Where(i => !string.IsNullOrWhiteSpace(i.InvoiceFilename)).ToList();
                if (!invoicesWithFile.Any())
                {
                    TempData.SetStatusMessageModel(new StatusMessageModel
                    {
                        Message = "No invoice file available to download", Severity = StatusMessageModel.StatusSeverity.Info
                    });
                    return RedirectToAction(nameof(List), new { storeId = CurrentStore.Id });
                }

                return await invoicesDownloadHelper.Process(invoicesWithFile, HttpContext.Request.GetAbsoluteRootUri());
        }

        return RedirectToAction(nameof(List), new { storeId = CurrentStore.Id });
    }

    private IActionResult NotSupported(string err)
    {
        TempData[WellKnownTempData.ErrorMessage] = err;
        return RedirectToAction(nameof(List), new { storeId = CurrentStore.Id });
    }

    // The node lookup comes first and the invoices are loaded after it, so nothing waits
    // between loading them and saving them. An invoice deleted in that last moment makes
    // the save fail for all of them; that is reported like any other refusal, because an
    // exception leaving plugin code makes BTCPay disable the plugin.
    private async Task<IActionResult> markPaid(string[] selectedItems, string markPaidDate, string markPaidTxId)
    {
        if (!VendorPayMarkPaid.TryParseDate(markPaidDate, out var enteredAt))
            return NotSupported("The paid date entered is not a date. No invoice was marked paid.");
        if (!VendorPayMarkPaid.TryParseTxId(markPaidTxId, out var txId))
            return NotSupported("The transaction ID entered is not 64 hexadecimal characters. No invoice was marked paid.");
        if (VendorPayMarkPaid.IsInTheFuture(enteredAt, DateTimeOffset.UtcNow))
            return NotSupported(VendorPayMarkPaid.FutureDateError);

        var lookup = txId is null ? null : await transactionLookup.FindAsync(txId, HttpContext.RequestAborted);

        await using var ctx = pluginDbContextFactory.CreateContext();
        var alreadyRecorded = lookup?.Transaction is null
            ? null
            : await ctx.PayrollInvoices
                .AsNoTracking()
                .Where(a => a.TxnId == txId && !selectedItems.Contains(a.Id) && a.User.StoreId == CurrentStore.Id)
                .ToListAsync();
        var invoices = await ctx.PayrollInvoices
            .Include(a => a.User)
            .Where(a => selectedItems.Contains(a.Id) && a.User.StoreId == CurrentStore.Id)
            .ToListAsync();

        var result = VendorPayMarkPaid.Apply(invoices, enteredAt, DateTimeOffset.UtcNow, txId, lookup, alreadyRecorded);
        if (result.Error is not null)
            return NotSupported(result.Error);
        try
        {
            await ctx.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return NotSupported("A selected invoice was changed or deleted at the same moment. No invoice was marked paid; select them again.");
        }

        // Mark Paid doesn't trigger "paid" email sending, it's something we can add in future versions
        var message = "Invoices successfully marked as paid";
        if (result.AmountsRecorded)
            message += $", with the amounts paid by transaction {txId}, read from your Bitcoin node";
        if (result.Warnings.Count > 0)
            message += ". " + string.Join(" ", result.Warnings);
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Message = message,
            Severity = result.Warnings.Count > 0 ? StatusMessageModel.StatusSeverity.Warning : StatusMessageModel.StatusSeverity.Success
        });
        return RedirectToAction(nameof(List), new { storeId = CurrentStore.Id });
    }

    public async Task<IActionResult> DownloadInvoices(string invoiceId)
    {
        if (CurrentStore is null)
            return NotFound();

        await using var ctx = pluginDbContextFactory.CreateContext();
        var invoice = ctx.PayrollInvoices
            .Include(a => a.User)
            .Single(a => a.Id == invoiceId && a.User.StoreId == CurrentStore.Id);
        return await invoicesDownloadHelper.Process([invoice], HttpContext.Request.GetAbsoluteRootUri());
    }


    private async Task<IActionResult> payInvoices(string[] selectedItems)
    {
        await using var ctx = pluginDbContextFactory.CreateContext();
        var invoices = ctx.PayrollInvoices
            .Include(a => a.User)
            .Where(a => selectedItems.Contains(a.Id) && a.User.StoreId == CurrentStore.Id)
            .ToList();

        // initialize exchange rates
        var rates = new Dictionary<string, decimal>();
        var settings = await pluginDbContextFactory.GetSettingAsync(CurrentStore.Id);
        var currencies = invoices.Select(a => a.Currency).Distinct().ToList();
        foreach (var currency in currencies)
            if (currency == VendorPayPluginConst.BTC_CRYPTOCODE)
            {
                rates.Add(currency, 1);
            }
            else
            {
                var rate = await rateFetcher.FetchRate(new CurrencyPair(currency, VendorPayPluginConst.BTC_CRYPTOCODE),
                    CurrentStore.GetStoreBlob().GetRateRules(defaultRulesCollection), new StoreIdRateContext(CurrentStore.Id), CancellationToken.None);
                if (rate.BidAsk == null)
                    throw new Exception("Currency is not supported");

                var adjustedRate = rate.BidAsk.Bid;
                if (settings?.InvoiceFiatConversionAdjustment == true)
                    adjustedRate = ApplyAdjustment(adjustedRate, settings.InvoiceFiatConversionAdjustmentPercentage);

                rates.Add(currency, adjustedRate);
            }

        var network = networkProvider.GetNetwork<BTCPayNetwork>(VendorPayPluginConst.BTC_CRYPTOCODE);
        var stonewallEnabled = settings?.StonewallEnabled == true;

        var splitInputs = new List<StonewallSplitInput>();
        foreach (var invoice in invoices)
        {
            var rate = rates[invoice.Currency];
            var satsAmount = (long)Math.Ceiling(invoice.Amount * rate * 100_000_000);

            invoice.AmountSats = satsAmount;
            invoice.State = VendorPayInvoiceState.AwaitingPayment;

            var extras = Array.Empty<string>();
            if (stonewallEnabled)
                extras = StonewallSplitter.SplitStoredExtras(invoice.ExtraAddresses)
                    .Where(e => IsValidAddress(e, network))
                    .ToArray();

            splitInputs.Add(new StonewallSplitInput(invoice.Id, satsAmount, invoice.Destination, extras));
        }

        var invoicesById = invoices.ToDictionary(i => i.Id);
        var plan = StonewallSplitter.PlanBatch(splitInputs);
        var outputs = plan.Outputs;

        // Sender-controlled decoy outputs matching the batch chunk size, so an
        // observer cannot tell payment chunks from the sender's own coins
        // returning to the wallet. The funds come straight back as fresh UTXOs.
        var decoyWarning = false;
        var decoysAdded = 0;
        if (stonewallEnabled && plan.DecoyCount > 0)
        {
            var decoysWanted = StonewallSplitter.ComputeDecoyCount(plan,
                settings.StonewallDecoyMinOutputs ?? StonewallSplitter.DefaultDecoyMinOutputs,
                settings.StonewallDecoyMaxOutputs ?? StonewallSplitter.DefaultDecoyMaxOutputs);
            var decoyAddresses = await TryReserveDecoyAddresses(decoysWanted, network);
            decoysAdded = decoyAddresses.Count;
            if (decoysAdded < decoysWanted)
                decoyWarning = true;
            outputs.AddRange(decoyAddresses.Select(a => new StonewallSplitOutput(null, a, plan.ChunkSats)));
        }

        var bip21 = new List<string>();
        foreach (var output in outputs)
        {
            var amountInBtc = output.Sats / 100_000_000m;
            var bip21New = network.GenerateBIP21(output.Address, amountInBtc);
            bip21New.QueryParams.Add("label",
                output.InvoiceId is null ? "Stonewall decoy (own wallet)" : invoicesById[output.InvoiceId].User.Name);
            bip21.Add(bip21New.ToString());
        }

        await ctx.SaveChangesAsync();

        var strRates = string.Join(", ", rates.Select(a => $"BTC/{a.Key}:{Math.Ceiling(100 / a.Value) / 100}"));
        var message = $"Vendor Pay on {DateTime.Now:yyyy-MM-dd} for {invoices.Count} invoices. {strRates}";
        if (stonewallEnabled && outputs.Count > invoices.Count)
        {
            message += $" Stonewall is on: payments are split into {plan.Outputs.Count} outputs across vendor-supplied addresses";
            if (decoysAdded > 0)
                message += $", plus {decoysAdded} matching output(s) back to your own wallet as decoys (those funds stay yours)";
            message += ". You will see more addresses than invoices when signing - this is expected, do not abort.";
        }
        if (decoyWarning)
            message += " Warning: decoy outputs could not be reserved from the wallet, so this batch pays without them (reduced privacy).";
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = decoyWarning ? StatusMessageModel.StatusSeverity.Warning : StatusMessageModel.StatusSeverity.Info,
            Message = message
        });

        return new RedirectToActionResult(nameof(UIWalletsController.WalletSend), "UIWallets",
            new { area = WalletsPlugin.Area, walletId = new WalletId(CurrentStore.Id, VendorPayPluginConst.BTC_CRYPTOCODE).ToString(), bip21 });
    }

    private decimal ApplyAdjustment(decimal originalAmount, double adjustmentPercent)
    {
        return originalAmount * (1 + (decimal)adjustmentPercent / 100m);
    }

    private async Task<List<string>> TryReserveDecoyAddresses(int count, BTCPayNetwork network)
    {
        var addresses = new List<string>();
        try
        {
            var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(VendorPayPluginConst.BTC_CRYPTOCODE);
            var derivation = CurrentStore.GetPaymentMethodConfig<DerivationSchemeSettings>(pmi, paymentMethodHandlers);
            if (derivation is null)
                return addresses;
            var wallet = walletProvider.GetWallet(network.CryptoCode);
            for (var i = 0; i < count; i++)
            {
                var reserved = await wallet.ReserveAddressAsync(CurrentStore.Id, derivation.AccountDerivation, "vendorpay-stonewall");
                if (reserved?.Address is null)
                    break;
                addresses.Add(reserved.Address.ToString());
            }
        }
        catch (Exception)
        {
            return new List<string>();
        }
        return addresses;
    }

    private static bool IsValidAddress(string address, BTCPayNetwork network)
    {
        try
        {
            _ = NBitcoin.BitcoinAddress.Create(address, network.NBitcoinNetwork);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [HttpGet("upload")]
    [Authorize(Policy = VendorPayPermissions.InvoicesManage, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> Upload(string storeId)
    {
        var settings = await pluginDbContextFactory.GetSettingAsync(storeId);
        var model = new VendorPayInvoiceUploadViewModel
        {
            Amount = 0,
            Currency = CurrentStore.GetStoreBlob().DefaultCurrency,
            PurchaseOrdersRequired = settings.PurchaseOrdersRequired,
            StonewallEnabled = settings.StonewallEnabled
        };

        await using var ctx = pluginDbContextFactory.CreateContext();
        model.VendorPayUsers = getPayrollUsers(ctx, CurrentStore.Id);
        if (!model.VendorPayUsers.Any())
            return NoUserResult(storeId);
        if (model.VendorPayUsers.Any())
            model.UserId = model.VendorPayUsers.First().Value;
        return View(model);
    }

    private static SelectList getPayrollUsers(PluginDbContext ctx, string storeId)
    {
        var payrollUsers = ctx.PayrollUsers.Where(a => a.StoreId == storeId && a.State == VendorPayUserState.Active)
            .Select(a => new SelectListItem { Text = $"{a.Name} <{a.Email}>", Value = a.Id })
            .ToList();
        return new SelectList(payrollUsers, nameof(SelectListItem.Value), nameof(SelectListItem.Text));
    }


    [HttpPost("upload")]
    [Authorize(Policy = VendorPayPermissions.InvoicesManage, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> Upload(string storeId, VendorPayInvoiceUploadViewModel model)
    {
        if (CurrentStore is null)
            return NotFound();

        var validation = await payrollInvoiceUploadHelper.Process(storeId, model.UserId, model);
        if (!validation.IsValid)
        {
            await using var ctx = pluginDbContextFactory.CreateContext();
            model.VendorPayUsers = getPayrollUsers(ctx, CurrentStore.Id);
            var settings = await pluginDbContextFactory.GetSettingAsync(storeId);
            model.PurchaseOrdersRequired = settings.PurchaseOrdersRequired;
            model.StonewallEnabled = settings.StonewallEnabled;
            validation.ApplyToModelState(ModelState);
            return View(model);
        }

        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Message = "Invoice uploaded successfully", Severity = StatusMessageModel.StatusSeverity.Success
        });

        return RedirectToAction(nameof(List), new { storeId = CurrentStore.Id });
    }

    [HttpGet("delete/{id}")]
    [Authorize(Policy = VendorPayPermissions.InvoicesManage, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> Delete(string id)
    {
        if (CurrentStore is null)
            return NotFound();

        await using var ctx = pluginDbContextFactory.CreateContext();

        var invoice = ctx.PayrollInvoices.Include(c => c.User)
            .SingleOrDefault(a => a.Id == id && a.User.StoreId == CurrentStore.Id);

        if (invoice == null)
            return NotFound();

        // TODO: Change logic so await payment is only set once user construct transaction
        var allowedStates = invoice.State is VendorPayInvoiceState.AwaitingApproval or VendorPayInvoiceState.AwaitingPayment;
        if (!allowedStates)
        {
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Message = "Invoice cannot be deleted as it has been actioned upon", Severity = StatusMessageModel.StatusSeverity.Error
            });
            return RedirectToAction(nameof(List), new { storeId = CurrentStore.Id });
        }

        return View("Confirm",
            new ConfirmModel("Delete Invoice", $"Do you really want to delete the invoice for {invoice.Amount} {invoice.Currency} from {invoice.User.Name}?",
                "Delete"));
    }

    [HttpPost("delete/{id}")]
    [Authorize(Policy = VendorPayPermissions.InvoicesManage, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> DeletePost(string id)
    {
        if (CurrentStore is null)
            return NotFound();

        await using var ctx = pluginDbContextFactory.CreateContext();

        var invoice = ctx.PayrollInvoices
            .Include(i => i.User)
            .SingleOrDefault(a => a.Id == id && a.User.StoreId == CurrentStore.Id);

        if (invoice == null)
            return NotFound();

        // TODO: Change logic so await payment is only set once user construct transaction
        var allowedStates = invoice.State is VendorPayInvoiceState.AwaitingApproval or VendorPayInvoiceState.AwaitingPayment;
        if (!allowedStates)
        {
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Message = "Invoice cannot be deleted as it has been actioned upon", Severity = StatusMessageModel.StatusSeverity.Error
            });
            return RedirectToAction(nameof(List), new { storeId = CurrentStore.Id });
        }

        ctx.Remove(invoice);
        await ctx.SaveChangesAsync();

        TempData.SetStatusMessageModel(
            new StatusMessageModel { Message = "Invoice deleted successfully", Severity = StatusMessageModel.StatusSeverity.Success });
        return RedirectToAction(nameof(List), new { storeId = CurrentStore.Id });
    }

    private IActionResult NoUserResult(string storeId)
    {
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Error,
            Html =
                $"To upload a payroll, you need to create a <a href='{Url.Action(nameof(VendorPayUserController.Create), "VendorPayUser", new { storeId })}' class='alert-link'>user</a> first",
            AllowDismiss = false
        });
        return RedirectToAction(nameof(List), new { storeId });
    }

    [HttpGet("adminnote/{id}")]
    [Authorize(Policy = VendorPayPermissions.InvoicesManage, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> AdminNote(string id)
    {
        if (CurrentStore is null)
            return NotFound();

        await using var ctx = pluginDbContextFactory.CreateContext();
        var invoice = ctx.PayrollInvoices.Include(c => c.User)
            .SingleOrDefault(a => a.Id == id && a.User.StoreId == CurrentStore.Id);

        if (invoice == null)
            return NotFound();

        var model = new AdminNoteViewModel { Id = invoice.Id, AdminNote = invoice.AdminNote };

        return View(model);
    }

    [HttpPost("adminnote/{id}")]
    [Authorize(Policy = VendorPayPermissions.InvoicesManage, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> AdminNote(AdminNoteViewModel model)
    {
        if (CurrentStore is null)
            return NotFound();

        await using var ctx = pluginDbContextFactory.CreateContext();

        var invoice = ctx.PayrollInvoices.Include(c => c.User)
            .SingleOrDefault(a => a.Id == model.Id && a.User.StoreId == CurrentStore.Id);
        if (invoice == null)
            return NotFound();
        invoice.AdminNote = model.AdminNote;

        await ctx.SaveChangesAsync();

        return RedirectToAction(nameof(List), new { storeId = CurrentStore.Id });
    }
}
