using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Tests;
using Microsoft.Playwright;
using NBitcoin;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Tests;

[Collection("Plugin Tests")]
[Trait("Category", "PlaywrightUITest")]
public class VendorPayPluginUITest : PlaywrightBaseTest
{
    private readonly SharedPluginTestFixture _fixture;

    public VendorPayPluginUITest(SharedPluginTestFixture fixture, ITestOutputHelper helper) : base(helper)
    {
        _fixture = fixture;
        if (_fixture.ServerTester == null) _fixture.Initialize(this);
        ServerTester = _fixture.ServerTester;
    }

    public ServerTester ServerTester { get; }

    public string TestDir { get; private set; }
    public string VendorPayUserName { get; private set; }
    public string VendorPayUserEmail { get; set; }

    [Fact]
    public async Task CreateVendorPayInvoiceWithoutUserTest()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        var expectedSeverity = StatusMessageModel.StatusSeverity.Error;
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        var invoiceCreationStatusText = (await FindAlertMessageAsync(expectedSeverity)).TextContentAsync();
        var actionNotCompleted = expectedSeverity == StatusMessageModel.StatusSeverity.Error &&
                                 (await invoiceCreationStatusText)?.Trim().ToLower().Contains("to upload a payroll, you need to create a user first") == true;
        Assert.True(actionNotCompleted);
    }

    [Fact]
    public async Task CreateVendorPayInvoiceTest()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        await MakeInvoiceFileUploadOptional();
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await CreateVendorPayInvoice("bcrt1qzyzvsqjqn9xzzdgcqhp8c2k9fm5x2napw00v9d");
    }

    [Fact]
    public async Task CreateVendorPayInvoiceTest_InvalidDestinationAddress()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        await MakeInvoiceFileUploadOptional();
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await Page.FillAsync("#Destination", "bcrt1qne099wszrhzg4ungad0hnwgjm60euwmzfnxv3h66tf");
        await Page.FillAsync("#Amount", "10");
        await Page.FillAsync("#Description", "Test vendor pay Invoice creation with invalid address");
        await Page.Locator("#Upload").ClickAsync();
        Assert.True(await Page.Locator(".text-danger:has-text('Invalid Destination, check format of address')").IsVisibleAsync());
    }

    [Fact]
    public async Task DeleteVendorPayInvoiceTest()
    {
        var expectedSeverity = StatusMessageModel.StatusSeverity.Success;
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        await MakeInvoiceFileUploadOptional();
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await CreateVendorPayInvoice("bcrt1qs758ursh4q9z627kt3pp5yysm78ddny6txaqgw");
        var deleteLink = await Page.QuerySelectorAsync("tr:has-text('AwaitingApproval') >> text=Delete");
        Assert.NotNull(deleteLink);
        await deleteLink.ClickAsync();
        await Page.Locator("button[type='submit']").ClickAsync();
        var invoiceDeletionStatusText = (await FindAlertMessageAsync(expectedSeverity)).TextContentAsync();
        Assert.Equal("Invoice deleted successfully", (await invoiceDeletionStatusText)?.Trim());
    }

    [Fact]
    public async Task CreateVendorPayUserTest()
    {
        var expectedSeverity = StatusMessageModel.StatusSeverity.Success;
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();
        var statusText = (await FindAlertMessageAsync(expectedSeverity)).TextContentAsync();
        Assert.Equal("User created successfully", (await statusText)?.Trim());
    }

    [Fact]
    public async Task VendorPaySettings_DisallowBlankInviteTemplate()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/settings");
        await Page.FillAsync("#UserInviteEmailSubject", string.Empty);
        await Page.FillAsync("#UserInviteEmailBody", string.Empty);
        await Page.Locator("#Edit").ClickAsync();

        Assert.True(await Page.Locator(".text-danger:has-text('Invite email subject cannot be empty')").IsVisibleAsync());
        Assert.True(await Page.Locator(".text-danger:has-text('Invite email template cannot be empty')").IsVisibleAsync());
    }

    [Fact]
    public async Task EmailConfirmation_UsesRegtestMempoolAddressPlaceholder()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);

        var storeId = user.StoreId;
        await GoToUrl($"/stores/{storeId}/email-settings");
        await Page.ClickAsync("#mailpit");
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        await GoToUrl($"/plugins/{storeId}/vendorpay/settings");
        await Page.Locator("#MakeInvoiceFileOptional").CheckAsync();
        await Page.Locator("#emailToggle").CheckAsync();
        await Page.FillAsync("#EmailOnInvoicePaidSubject", "[VendorPay] Invoice paid");
        await Page.FillAsync("#EmailOnInvoicePaidBody", "Address tracker: {MempoolAddress}");
        await Page.Locator("#Edit").ClickAsync();
        await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success);

        await GoToUrl($"/plugins/{storeId}/vendorpay/users/list");
        await CreateVendorPayUser();
        await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success);

        const string destination = "bcrt1qaeqay34jh9y3j4q5qkavuj2evj439hj7nprlvs";
        await GoToUrl($"/plugins/{storeId}/vendorpay/list");
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await CreateVendorPayInvoice(destination);

        var firstRowCheckbox = Page.Locator("tbody tr.mass-action-row").First.Locator("input.mass-action-select");
        await MarkFirstInvoicePaid();
        await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success);

        await firstRowCheckbox.CheckAsync();
        var emailMessage = await ServerTester.AssertHasEmail(async () =>
        {
            await Page.ClickAsync("#emailconfirmation");
            await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success);
        });

        Assert.Contains("https://mempool.space/regtest/address/", emailMessage.Text);
        Assert.Contains(destination, emailMessage.Text);
    }

    // An unconfirmed payment is in the node's mempool, so Mark Paid with its txid
    // records the amount the transaction sent and the time the node first saw it.
    [Fact]
    public async Task MarkPaid_WithUnconfirmedTransaction_RecordsAmountAndTime()
    {
        var (storeId, destination) = await SetUpStoreWithInvoice();
        var sent = Money.Coins(0.00123456m);
        var txId = (await ServerTester.ExplorerNode.SendToAddressAsync(destination, sent, cancellationToken: TestContext.Current.CancellationToken)).ToString();

        await MarkFirstInvoicePaid(txId, "2020-01-01T00:00:00Z");

        var alert = await (await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success)).TextContentAsync();
        Assert.Contains(txId, alert);
        Assert.NotNull(await Page.Locator($"a[href='https://mempool.space/tx/{txId}']").ElementHandleAsync());

        var row = (await VendorPayReportRow(storeId, txId))!;
        Assert.Equal(sent.ToDecimal(MoneyUnit.BTC), row.PaymentAmount);
        Assert.Equal("BTC", row.PaymentCurrency);
        Assert.True(row.PaidInWallet);
        // The mempool time wins over the date entered.
        Assert.InRange(row.TransactionDate!.Value, DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow.AddMinutes(1));
    }

    // The regtest node runs without txindex, so once the payment confirms the node no
    // longer has it: the txid and the date entered are recorded, and no amount.
    [Fact]
    public async Task MarkPaid_WithTransactionTheNodeLacks_RecordsTxIdAndEnteredDate()
    {
        var (storeId, destination) = await SetUpStoreWithInvoice();
        var txId = (await ServerTester.ExplorerNode.SendToAddressAsync(destination, Money.Coins(0.0005m), cancellationToken: TestContext.Current.CancellationToken)).ToString();
        await ServerTester.ExplorerNode.GenerateAsync(1, TestContext.Current.CancellationToken);

        await MarkFirstInvoicePaid(txId, "2026-10-30T15:00:00Z");

        var alert = await (await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Warning)).TextContentAsync();
        Assert.Contains("does not have transaction", alert);

        var row = (await VendorPayReportRow(storeId, txId))!;
        Assert.Equal(new DateTimeOffset(2026, 10, 30, 15, 0, 0, TimeSpan.Zero), row.TransactionDate);
        Assert.Null(row.PaymentAmount);
        Assert.False(row.PaidInWallet);
    }

    // Submitted with Enter in the txid field: the refusal proves Enter reaches Mark
    // Paid rather than the form's first button, Email Confirmation.
    [Fact]
    public async Task MarkPaid_WithTransactionPayingSomeoneElse_IsRefused()
    {
        var (storeId, _) = await SetUpStoreWithInvoice();
        var elsewhere = new Key().GetAddress(ScriptPubKeyType.Segwit, Network.RegTest);
        var txId = (await ServerTester.ExplorerNode.SendToAddressAsync(elsewhere, Money.Coins(0.0005m), cancellationToken: TestContext.Current.CancellationToken)).ToString();

        await MarkFirstInvoicePaid(txId, null, pressEnter: true);

        var alert = await (await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Error)).TextContentAsync();
        Assert.Contains("pays nothing to", alert);
        var stateCell = Page.Locator("tbody tr.mass-action-row").First.Locator("td").Nth(5);
        Assert.DoesNotContain("Completed", await stateCell.TextContentAsync());
        Assert.Null(await VendorPayReportRow(storeId, txId, required: false));
    }

    // Two invoices to one address, paid by one transaction and marked paid one at a time:
    // the second finds the first already recorded for that transaction, so it is not given
    // the same output again.
    [Fact]
    public async Task MarkPaid_SecondInvoiceOnAnAddressAlreadyRecordedForTheTransaction_RecordsNoAmount()
    {
        var (_, destination) = await SetUpStoreWithInvoice();
        var txId = (await ServerTester.ExplorerNode.SendToAddressAsync(destination, Money.Coins(0.0005m), cancellationToken: TestContext.Current.CancellationToken)).ToString();

        await MarkFirstInvoicePaid(txId);
        Assert.Contains("with the amounts paid by transaction", await (await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success)).TextContentAsync());

        // The first invoice is completed, so the same destination is accepted again.
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await CreateVendorPayInvoice(destination.ToString());

        // The list is newest first.
        await MarkFirstInvoicePaid(txId);
        var alert = await (await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Warning)).TextContentAsync();
        Assert.Contains("share a payout address", alert);
        Assert.DoesNotContain("with the amounts paid by transaction", alert);
    }

    // Enter in the date picker's hour field is the picker's own "time entered" key, and
    // the picker stores the hour typed only when it handles that key. Mark Paid must not
    // be confirmed by it: the invoice would be dated at midnight, without the hour.
    [Fact]
    public async Task MarkPaid_EnterInThePickersTimeField_KeepsTheDialogOpen_AndTheHourTyped()
    {
        var (storeId, destination) = await SetUpStoreWithInvoice();
        // A confirmed transaction the regtest node no longer has, so the date entered is the one recorded.
        var txId = (await ServerTester.ExplorerNode.SendToAddressAsync(destination, Money.Coins(0.0005m), cancellationToken: TestContext.Current.CancellationToken)).ToString();
        await ServerTester.ExplorerNode.GenerateAsync(1, TestContext.Current.CancellationToken);

        await Page.Locator("tbody tr.mass-action-row").First.Locator("input.mass-action-select").CheckAsync();
        var modal = Page.Locator("#MarkPaidModal");

        // What a cancelled dialog held is gone when it is opened again.
        await Page.ClickAsync("#markpaid");
        await modal.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await Page.FillAsync("#MarkPaidTxId", new string('a', 64));
        await Page.EvaluateAsync("() => document.getElementById('MarkPaidDate')._flatpickr.setDate(new Date(2020, 0, 1), true)");
        await modal.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Cancel" }).ClickAsync();
        await modal.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden });

        await Page.ClickAsync("#markpaid");
        await modal.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.Equal("", await Page.InputValueAsync("#MarkPaidTxId"));
        Assert.Equal("", await Page.EvaluateAsync<string>("() => document.getElementById('MarkPaidDate').value"));

        await Page.FillAsync("#MarkPaidTxId", txId);
        // A day picked on the calendar is that day at 00:00:00 local time.
        await Page.EvaluateAsync("() => document.getElementById('MarkPaidDate')._flatpickr.setDate(new Date(2026, 9, 30), true)");
        // Escape with the calendar open closes the calendar, not the dialog with what was typed in it.
        await Page.ClickAsync("#MarkPaidModal input.flatdtpicker[type=text]");
        var hour = Page.Locator("#MarkPaidModal .flatpickr-hour");
        await hour.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await Page.Keyboard.PressAsync("Escape");
        await hour.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden });
        // Bootstrap drops "show" the moment it starts hiding, before the fade that keeps the dialog visible a little longer.
        Assert.True(await Page.EvaluateAsync<bool>("() => document.getElementById('MarkPaidModal').classList.contains('show')"));
        Assert.Equal(txId, await Page.InputValueAsync("#MarkPaidTxId"));

        await Page.ClickAsync("#MarkPaidModal input.flatdtpicker[type=text]");
        await hour.FillAsync("15");
        await hour.PressAsync("Enter");

        var expected = await Page.EvaluateAsync<string>("() => new Date(2026, 9, 30, 15, 0, 0).toISOString()");
        Assert.Equal(expected, await Page.EvaluateAsync<string>("() => document.getElementById('MarkPaidDate')?.value ?? 'the form was submitted'"));
        Assert.True(await Page.Locator("#MarkPaidModal").IsVisibleAsync());

        await Page.ClickAsync("#MarkPaidConfirm");
        await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Warning);
        var row = (await VendorPayReportRow(storeId, txId))!;
        Assert.Equal(DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture), row.TransactionDate);
    }

    [Fact]
    public async Task CreateVendorPayUserTest_PasswordMismatch()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { Name = "Create User" }).ClickAsync();
        await Page.FillAsync("#Email", user.Email);
        await Page.FillAsync("#Name", "TestUser");
        await Page.FillAsync("#Password", "123456");
        await Page.FillAsync("#ConfirmPassword", "1234567");
        await Page.Locator("#Create").ClickAsync();
        Assert.True(await Page.Locator(".text-danger:has-text('Password fields don\\'t match')").IsVisibleAsync());
    }

    [Fact]
    public async Task DisableAndReEnablePayrollUserTest()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        var expectedSeverity = StatusMessageModel.StatusSeverity.Success;
        await CreateVendorPayUser();
        var userRow = Page.GetByText(VendorPayUserName).First.Locator("xpath=ancestor::tr");
        Assert.NotNull(userRow);
        await userRow.GetByRole(AriaRole.Button).Last.ClickAsync();
        await Page.GetByText("Disable").ClickAsync();
        await Page.Locator("button[type='submit']").ClickAsync();
        var disabledStatusText = (await FindAlertMessageAsync(expectedSeverity)).TextContentAsync();
        Assert.Equal("User disabled successfully", (await disabledStatusText)?.Trim());
        await Page.GetByRole(AriaRole.Tab, new PageGetByRoleOptions { NameRegex = new Regex(@"^All\b") }).ClickAsync();
        var allUserRow = Page.GetByText(VendorPayUserName).First.Locator("xpath=ancestor::tr");
        await allUserRow.GetByRole(AriaRole.Button).Last.ClickAsync();
        await Page.GetByText("Activate").ClickAsync();
        await Page.Locator("button[type='submit']").ClickAsync();
        var activateStatusText = (await FindAlertMessageAsync(expectedSeverity)).TextContentAsync();
        Assert.Equal("User activated successfully", (await activateStatusText)?.Trim());
    }

    [Fact]
    public async Task DeletePayrollUserTest()
    {
        var expectedSeverity = StatusMessageModel.StatusSeverity.Success;
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();
        var userRow = Page.GetByText(VendorPayUserName).First.Locator("xpath=ancestor::tr");
        Assert.NotNull(userRow);
        await userRow.GetByRole(AriaRole.Button).Last.ClickAsync();
        await Page.Locator("a.dropdown-item.text-danger", new PageLocatorOptions { HasTextString = "Delete" }).ClickAsync();
        await Page.Locator("button[type='submit']").ClickAsync();
        var statusText = (await FindAlertMessageAsync(expectedSeverity)).TextContentAsync();
        Assert.Equal("User deleted successfully", (await statusText)?.Trim());
    }

    [Fact]
    public async Task EditPayrollUserTest()
    {
        await InitializePlaywright(ServerTester);
        var expectedSeverity = StatusMessageModel.StatusSeverity.Success;
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();
        var userRow = Page.GetByText(VendorPayUserName).First.Locator("xpath=ancestor::tr");
        Assert.NotNull(userRow);
        await userRow.GetByRole(AriaRole.Button).Last.ClickAsync();
        await Page.GetByText("Edit").ClickAsync();
        var newName = "Nosa";
        await Page.FillAsync("#Name", newName);
        await Page.FillAsync("#Email", "testuser@example.com");
        await Page.FillAsync("#reminderInput", "2");
        await Page.Locator("#addReminder").ClickAsync();
        await SelectCategory("Employees");
        await Page.Locator("#Edit").ClickAsync();
        var statusText = (await FindAlertMessageAsync(expectedSeverity)).TextContentAsync();
        Assert.Equal("User details updated successfully", (await statusText)?.Trim());
        await Page.WaitForSelectorAsync($"text={newName}");
        var updatedRow = Page.GetByText(newName).First.Locator("xpath=ancestor::tr");
        Assert.NotNull(updatedRow);
        var categoriesCell = updatedRow.Locator("td").Nth(2);
        var categoriesText = await categoriesCell.TextContentAsync();
        Assert.Contains("Employees", categoriesText?.Trim());
        var filterDropdown = Page.Locator(".dropdown-toggle", new PageLocatorOptions { HasTextString = "All" });
        await filterDropdown.ClickAsync();
        var employeesOption = Page.Locator(".dropdown-menu .dropdown-item", new PageLocatorOptions { HasTextString = "Employees" });
        Assert.True(await employeesOption.CountAsync() > 0, "Employees label not found in filter dropdown");
        await employeesOption.ClickAsync();
        await Page.WaitForSelectorAsync($"text={newName}");
        var filteredRowCount = await Page.Locator("tr", new PageLocatorOptions { HasTextString = newName }).CountAsync();
        Assert.True(filteredRowCount > 0, "User row not visible when filtering by Employees category");
        var newRecordCount = await Page.Locator("tr", new PageLocatorOptions { HasTextString = newName }).CountAsync();
        Assert.True(newRecordCount > 0, "Updated user row not found.");
    }

    [Fact]
    public async Task ResetVendorPayUserPasswordTest()
    {
        await InitializePlaywright(ServerTester);
        var expectedSeverity = StatusMessageModel.StatusSeverity.Success;
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();
        var userRow = Page.GetByText(VendorPayUserName).First.Locator("xpath=ancestor::tr");
        Assert.NotNull(userRow);
        await userRow.GetByRole(AriaRole.Button).Last.ClickAsync();
        await Page.GetByText("Edit").ClickAsync();
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameRegex = new Regex("reset password", RegexOptions.IgnoreCase) }).ClickAsync();
        await Page.FillAsync("#NewPassword", "123456789");
        await Page.FillAsync("#ConfirmNewPassword", "123456789");
        await Page.Locator("#ResetPassword").ClickAsync();
        var statusText = (await FindAlertMessageAsync(expectedSeverity)).TextContentAsync();
        Assert.Equal("User details updated successfully", (await statusText)?.Trim());
    }

    [Fact]
    public async Task PublicVendorPayUserChangePasswordTest()
    {
        await InitializePlaywright(ServerTester);
        var expectedSeverity = StatusMessageModel.StatusSeverity.Success;
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        var popupTask = Page.Context.WaitForPageAsync();
        await Page.Locator("a", new PageLocatorOptions { HasTextRegex = new Regex("Public Invoice Upload", RegexOptions.IgnoreCase) }).ClickAsync();
        var popup = await popupTask;
        await popup.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        await popup.FillAsync("#Email", VendorPayUserEmail);
        await popup.FillAsync("#Password", "123456");
        await popup.ClickAsync("button[type='submit']");
        await popup.Locator("#StatusOptionsToggle").ClickAsync();
        await popup.Locator("a.dropdown-item", new PageLocatorOptions { HasTextRegex = new Regex("change password", RegexOptions.IgnoreCase) }).ClickAsync();
        await popup.FillAsync("#CurrentPassword", "123456");
        await popup.FillAsync("#NewPassword", "1234567");
        await popup.FillAsync("#ConfirmNewPassword", "1234567");
        await popup.ClickAsync("button[type='submit']");
        var statusText = (await FindAlertMessageAsync(new[] { expectedSeverity }, popup)).TextContentAsync();
        Assert.Equal("Password successfully changed", (await statusText)?.Trim());
    }

    [Fact]
    public async Task AccountlessInvoiceUpload_HappyPath()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();

        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);

        var storeId = user.StoreId;
        var uploadCode = $"CODE{Guid.NewGuid():N}"[..10];
        const string descriptionQuestion = "How many people were at the meetup?";

        await ConfigureAccountlessUploadSettings(storeId, uploadCode, descriptionQuestion);

        // Reload settings to verify persistence and capture the accountless link
        await GoToUrl($"/plugins/{storeId}/vendorpay/settings");
        Assert.True(await Page.Locator("#MakeInvoiceFileOptional").IsCheckedAsync());
        Assert.True(await Page.Locator("#accountlessUploadToggle").IsCheckedAsync());
        Assert.Equal(descriptionQuestion, await Page.InputValueAsync("#DescriptionTitle"));

        await Page.WaitForSelectorAsync("#accountlessUploadLink");
        var accountlessLink = await Page.InputValueAsync("#accountlessUploadLink");
        Assert.False(string.IsNullOrWhiteSpace(accountlessLink));

        // Open accountless upload page and complete the form
        var accountlessPage = await Page.Context.NewPageAsync();
        await accountlessPage.GotoAsync(accountlessLink);
        await accountlessPage.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        await accountlessPage.WaitForSelectorAsync($"text={descriptionQuestion}");

        var accountlessEmail = $"meetup-{RandomUtils.GetUInt256().ToString()[^10..]}@example.com";
        const string accountlessName = "Accountless Tester";
        const string destinationAddress = "bcrt1qaeqay34jh9y3j4q5qkavuj2evj439hj7nprlvs";
        /*  more addresses for future if needed
        bcrt1q8eehdf2ye6jzyp2j5kaj04swu87f45e8lqv8yy
        bcrt1q6q7z54w9u8nxz2k322hzsfknn4u8g90khu5rct
        bcrt1qvdj727gddc4s2zdppz6f2d6wml4hkww6alj07v
        bcrt1q02yz4j0ttyjxjfx6yz4mlw40lat6c0xe9k5824
         */

        await accountlessPage.FillAsync("#UploadCode", uploadCode);
        await accountlessPage.FillAsync("#Name", accountlessName);
        await accountlessPage.FillAsync("#Email", accountlessEmail);
        await accountlessPage.FillAsync("#Destination", destinationAddress);
        await accountlessPage.FillAsync("#Amount", "25");
        await accountlessPage.FillAsync("#Currency", "USD");
        await accountlessPage.FillAsync("#Description", "About 42 attendees");

        // Wait for form to be fully loaded and submit button to be ready
        var submitButton = accountlessPage.Locator("button[type='submit']");
        await submitButton.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 10000 });

        // Click submit and wait for navigation
        await submitButton.ClickAsync();

        // Check for validation errors
        var validationErrors = accountlessPage.Locator(".text-danger:visible");
        var errorCount = await validationErrors.CountAsync();
        if (errorCount > 0)
        {
            var errorText = await validationErrors.First.TextContentAsync();
            Assert.Fail($"Form validation failed: {errorText}");
        }

        await accountlessPage.WaitForSelectorAsync("h2:has-text('Invoice Uploaded Successfully!')", new PageWaitForSelectorOptions { Timeout = 60000 });
        await accountlessPage.CloseAsync();

        // Verify invoice appears in admin list view (Active tab by default)
        await GoToUrl($"/plugins/{storeId}/vendorpay/list");
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        // Wait for the table to load
        await Page.WaitForSelectorAsync("table.mass-action tbody", new PageWaitForSelectorOptions { Timeout = 10000 });

        await Page.ScreenshotAsync(new PageScreenshotOptions { Path = $"invoice-list-{storeId}.png" });

        // Check all rows in the table
        var allRows = Page.Locator("table.mass-action tbody tr.mass-action-row");
        var totalRows = await allRows.CountAsync();

        // Look for the invoice by the visible user name
        var newInvoiceRow = Page.Locator("table.mass-action tbody tr.mass-action-row", new PageLocatorOptions { HasTextString = accountlessName });
        var rowCount = await newInvoiceRow.CountAsync();

        Assert.True(rowCount > 0, $"Accountless invoice not found. Name: {accountlessName}, Total rows: {totalRows}, Matching rows: {rowCount}");
        Assert.True(await newInvoiceRow.First.Locator("text=AwaitingApproval").IsVisibleAsync());

        // Configure email settings to use MailPit
        await GoToUrl($"/stores/{storeId}/email-settings");
        await Page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        
        // Click "Use mailpit" button to auto-configure email settings
        await Page.ClickAsync("#mailpit");
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        // Enable email uploader confirmation in VendorPay settings
        await GoToUrl($"/plugins/{storeId}/vendorpay/settings");
        await Page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        
        // Ensure accountless upload is still enabled and expand the section
        if (!await Page.Locator("#accountlessUploadToggle").IsCheckedAsync())
        {
            await Page.Locator("#accountlessUploadToggle").ClickAsync();
        }
        
        // Enable email uploader confirmation toggle
        await Page.Locator("#emailUploaderUploadToggle").SetCheckedAsync(true);
        
        // Fill in email subject and body
        await Page.FillAsync("#EmailUploaderOnInvoiceUploadedSubject", "[VendorPay] Invoice Upload Confirmation");
        await Page.FillAsync("#EmailUploaderOnInvoiceUploadedBody", "Hello {VendorName},\n\nThank you for uploading your invoice.\n\nInvoice ID: {InvoiceId}\nAmount: {Amount} {Currency}\n\nThank you,\n{StoreName}");
        
        // Save settings
        await Page.ClickAsync("button[type='submit']");
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        // Upload second invoice and verify email is sent
        var secondEmail = $"meetup2-{RandomUtils.GetUInt256().ToString()[^10..]}@example.com";
        const string secondName = "Second Uploader";
        const string secondDestination = "bcrt1q8eehdf2ye6jzyp2j5kaj04swu87f45e8lqv8yy";
        
        var secondUploadPage = await Page.Context.NewPageAsync();
        await secondUploadPage.GotoAsync(accountlessLink);
        await secondUploadPage.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        
        await secondUploadPage.FillAsync("#UploadCode", uploadCode);
        await secondUploadPage.FillAsync("#Name", secondName);
        await secondUploadPage.FillAsync("#Email", secondEmail);
        await secondUploadPage.FillAsync("#Destination", secondDestination);
        await secondUploadPage.FillAsync("#Amount", "50");
        await secondUploadPage.FillAsync("#Currency", "USD");
        await secondUploadPage.FillAsync("#Description", "About 100 attendees");
        
        // Submit and wait for success
        var secondSubmitButton = secondUploadPage.Locator("button[type='submit']");
        await secondSubmitButton.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 10000 });
        
        var emailMessage = await ServerTester.AssertHasEmail(async () =>
        {
            await secondSubmitButton.ClickAsync();
            await secondUploadPage.WaitForSelectorAsync("h2:has-text('Invoice Uploaded Successfully!')", new PageWaitForSelectorOptions { Timeout = 60000 });
        });
        
        await secondUploadPage.CloseAsync();
        
        // Verify email was sent correctly
        Assert.Equal("[VendorPay] Invoice Upload Confirmation", emailMessage.Subject);
        Assert.Contains("Thank you for uploading your invoice", emailMessage.Text);
        Assert.Equal(secondEmail, emailMessage.To[0].Address);
        Assert.Contains(secondName, emailMessage.Text);
        
        // Verify second invoice appears in admin list
        await GoToUrl($"/plugins/{storeId}/vendorpay/list");
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await Page.WaitForSelectorAsync("table.mass-action tbody", new PageWaitForSelectorOptions { Timeout = 10000 });
        
        var secondInvoiceRow = Page.Locator("table.mass-action tbody tr.mass-action-row", new PageLocatorOptions { HasTextString = secondName });
        var secondRowCount = await secondInvoiceRow.CountAsync();
        
        Assert.True(secondRowCount > 0, $"Second accountless invoice not found. Name: {secondName}");
        Assert.True(await secondInvoiceRow.First.Locator("text=AwaitingApproval").IsVisibleAsync());
    }

    // BIT-ROT: Playwright selector `.dropdown-menu .dropdown-item` matches the
    // plugin-nav "Installed Plugins" link instead of the label filter dropdown,
    // and the click retries until TimeoutException. Needs a more specific
    // locator scoped to the vendorpay list page's dropdown.
    [Fact(Skip = "bit-rot: dropdown selector matches wrong element after CSS/nav change")]
    public async Task UserLabels_FilterByLabel()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");

        await CreateVendorPayUser("Employees");
        await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success);
        var employeeUserName = VendorPayUserName;

        await CreateVendorPayUser("Grantees");
        await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success);
        var granteeUserName = VendorPayUserName;

        var filterDropdown = Page.Locator("button.btn-sm.dropdown-toggle");
        Assert.True(await filterDropdown.CountAsync() > 0, "Filter dropdown not found");
        await filterDropdown.ClickAsync();
        await Page.Locator(".dropdown-menu .dropdown-item span", new PageLocatorOptions { HasTextString = "Employees" }).ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        Assert.True(await Page.Locator("tbody tr", new PageLocatorOptions { HasTextString = employeeUserName }).CountAsync() > 0,
            "Employee user not visible when filtering by Employees");

        await Page.Locator("button.btn-sm.dropdown-toggle").ClickAsync();
        await Page.Locator(".dropdown-menu .dropdown-item", new PageLocatorOptions { HasTextString = "All" }).First.ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        Assert.True(await Page.Locator("tbody tr", new PageLocatorOptions { HasTextString = employeeUserName }).CountAsync() > 0);
        Assert.True(await Page.Locator("tbody tr", new PageLocatorOptions { HasTextString = granteeUserName }).CountAsync() > 0);
    }

    [Fact]
    public async Task UserLabels_EditLabel_UpdatesOnUsersPage()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");

        await CreateVendorPayUser("OldLabel");
        await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success);

        var filterDropdown = Page.Locator("button.dropdown-toggle", new PageLocatorOptions { HasTextString = "All" });
        await filterDropdown.ClickAsync();
        await Page.Locator(".dropdown-menu .dropdown-item", new PageLocatorOptions { HasTextString = "Manage Labels" }).ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        Assert.True(await Page.Locator("h2", new PageLocatorOptions { HasTextString = "Manage User Labels" }).IsVisibleAsync());
        Assert.True(await Page.Locator("td", new PageLocatorOptions { HasTextString = "OldLabel" }).IsVisibleAsync());
        await Page.Locator(".btn-edit", new PageLocatorOptions { HasText = "Edit" }).First.ClickAsync();
        await Page.WaitForSelectorAsync("#EditLabelModal.show", new PageWaitForSelectorOptions { Timeout = 5000 });
        await Page.FillAsync("#EditLabelInput", "NewLabel");
        await Page.Locator("#EditLabelModal button[type='submit']").ClickAsync();
        var statusText = await (await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success)).TextContentAsync();
        Assert.Contains("renamed", statusText, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, await Page.Locator("td", new PageLocatorOptions { HasTextString = "OldLabel" }).CountAsync());
        Assert.True(await Page.Locator("td", new PageLocatorOptions { HasTextString = "NewLabel" }).IsVisibleAsync());

        await Page.Locator("a", new PageLocatorOptions { HasTextString = "Vendor Pay Users" }).ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        var userRow = Page.GetByText(VendorPayUserName).First.Locator("xpath=ancestor::tr");
        var labelsCell = userRow.Locator("td").Nth(2);
        var labelsText = await labelsCell.TextContentAsync();
        Assert.Contains("NewLabel", labelsText?.Trim());
        Assert.DoesNotContain("OldLabel", labelsText?.Trim());
    }

    [Fact]
    public async Task UserLabels_DeleteLabel_RemovedFromUsersPage()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");

        await CreateVendorPayUser("ToDelete");
        await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success);

        var filterDropdown = Page.Locator("button.dropdown-toggle", new PageLocatorOptions { HasTextString = "All" });
        await filterDropdown.ClickAsync();
        await Page.Locator(".dropdown-menu .dropdown-item", new PageLocatorOptions { HasTextString = "Manage Labels" }).ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await Page.Locator("a.text-danger, a", new PageLocatorOptions { HasTextString = "Delete" }).First.ClickAsync();

        await Page.Locator("button[type='submit']").ClickAsync();

        var statusText = await (await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success)).TextContentAsync();
        Assert.Contains("deleted", statusText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await Page.Locator("td", new PageLocatorOptions { HasTextString = "ToDelete" }).CountAsync());

        await Page.Locator("a", new PageLocatorOptions { HasTextString = "Vendor Pay Users" }).ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        var userRow = Page.GetByText(VendorPayUserName).First.Locator("xpath=ancestor::tr");
        var labelsCell = userRow.Locator("td").Nth(2);
        var labelsText = await labelsCell.TextContentAsync();
        Assert.DoesNotContain("ToDelete", labelsText?.Trim());
        Assert.Equal(0, await Page.Locator("button.dropdown-toggle", new PageLocatorOptions { HasTextString = "All" }).CountAsync());
    }

    [Fact]
    public async Task PayByCategory_DropdownNotShownWhenNoLabelsAssigned()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");

        await CreateVendorPayUser();
        await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success);

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        await MakeInvoiceFileUploadOptional();
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await CreateVendorPayInvoice("bcrt1qzyzvsqjqn9xzzdgcqhp8c2k9fm5x2napw00v9d");

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        var filterBtn = Page.Locator("button#labelFilterBtn");
        Assert.Equal(0, await filterBtn.CountAsync());
    }


    [Fact]
    public async Task PayByCategory_PaysAllInvoicesForLabel()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/stores/{user.StoreId}/onchain/BTC");
        await AddDerivationScheme();

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser("Staff");
        await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success);

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        await MakeInvoiceFileUploadOptional();

        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await CreateVendorPayInvoice("bcrt1qzyzvsqjqn9xzzdgcqhp8c2k9fm5x2napw00v9d");
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await CreateVendorPayInvoice("bcrt1qs758ursh4q9z627kt3pp5yysm78ddny6txaqgw");

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        var awaitingRows = Page.Locator("tbody tr.mass-action-row", new PageLocatorOptions { HasTextString = "AwaitingApproval" });
        var awaitingCount = await awaitingRows.CountAsync();
        Assert.True(awaitingCount >= 2, $"Expected at least 2 AwaitingApproval invoices, found {awaitingCount}");

        var filterBtn = Page.Locator("button#combinedFilterBtn");
        Assert.True(await filterBtn.CountAsync() > 0, "Combined filter button not found");
        await filterBtn.ClickAsync();

        var staffOption = Page.Locator(".dropdown-menu .dropdown-item", new PageLocatorOptions { HasTextString = "Staff" });
        Assert.True(await staffOption.CountAsync() > 0, "Staff label not found in filter dropdown");
        await staffOption.ClickAsync();

        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        var checkedBoxes = Page.Locator("input.mass-action-select:checked");
        var checkedCount = await checkedBoxes.CountAsync();
        Assert.True(checkedCount >= 2, $"Expected at least 2 checked invoices after label filter, found {checkedCount}");

        var payInvoicesBtn = Page.Locator("#payinvoices");
        await payInvoicesBtn.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 5000
        });
        Assert.True(await payInvoicesBtn.IsVisibleAsync(), "Pay Invoices button not visible after label filter");

        await payInvoicesBtn.ClickAsync();
        await Page.WaitForURLAsync(new Regex("/wallets/.+/send", RegexOptions.IgnoreCase), new PageWaitForURLOptions { Timeout = 15000 });
        var alert = await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Info);
        var alertText = (await alert.TextContentAsync())?.Trim();
        Assert.Contains("2 invoices", alertText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FilterByStatus_ShowsOnlyMatchingInvoices()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();
        await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success);

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        await MakeInvoiceFileUploadOptional();

        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await CreateVendorPayInvoice("bcrt1qzyzvsqjqn9xzzdgcqhp8c2k9fm5x2napw00v9d");
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await CreateVendorPayInvoice("bcrt1qs758ursh4q9z627kt3pp5yysm78ddny6txaqgw");

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        var awaitingRowsBefore = Page.Locator("tbody tr.mass-action-row", new PageLocatorOptions { HasTextString = "AwaitingApproval" });
        Assert.True(await awaitingRowsBefore.CountAsync() >= 2,
            "Expected at least 2 AwaitingApproval invoices to seed the filter test");

        var filterBtn = Page.Locator("button#combinedFilterBtn");
        Assert.True(await filterBtn.CountAsync() > 0, "Combined filter button not found");
        await filterBtn.ClickAsync();

        var awaitingApprovalOption = Page.Locator(".dropdown-menu .dropdown-item",
            new PageLocatorOptions { HasTextString = "Awaiting Approval" });
        Assert.True(await awaitingApprovalOption.CountAsync() > 0,
            "'Awaiting Approval' status option not found in filter dropdown");
        await awaitingApprovalOption.First.ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        var url = Page.Url;
        Assert.Contains("statusFilter=AwaitingApproval", url, StringComparison.OrdinalIgnoreCase);

        var awaitingRowsAfter = Page.Locator("tbody tr.mass-action-row", new PageLocatorOptions { HasTextString = "AwaitingApproval" });
        Assert.True(await awaitingRowsAfter.CountAsync() >= 2,
            "Expected awaiting-approval invoices to remain visible after filter applied");

        var filterBtnText = await Page.Locator("button#combinedFilterBtn").TextContentAsync();
        Assert.Contains("Awaiting Approval", filterBtnText ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    // BIT-ROT: hangs indefinitely under CI (past the 12min step-timeout) with
    // no output after Playwright login/setup. Suspected same shape as
    // UserLabels_FilterByLabel above - a stale locator that retries forever
    // without a hard timeout. Needs investigation.
    [Fact(Skip = "bit-rot: hangs indefinitely, cause not yet isolated")]
    public async Task FilterByStatus_PreservedAcrossActiveAllTabs()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();
        await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success);

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        await MakeInvoiceFileUploadOptional();
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await CreateVendorPayInvoice("bcrt1qzyzvsqjqn9xzzdgcqhp8c2k9fm5x2napw00v9d");

        // Apply the status filter on the Active tab via direct URL (avoids dropdown UI flake).
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list?statusFilter=AwaitingApproval");
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        var allTab = Page.Locator("a#all-view");
        Assert.True(await allTab.CountAsync() > 0, "All-view tab not found");
        await allTab.ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        var afterUrl = Page.Url;
        Assert.Contains("all=true", afterUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("statusFilter=AwaitingApproval", afterUrl, StringComparison.OrdinalIgnoreCase);

        var filterBtnText = await Page.Locator("button#combinedFilterBtn").TextContentAsync();
        Assert.Contains("Awaiting Approval", filterBtnText ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // And back to Active - filter must still survive.
        var activeTab = Page.Locator("a#active-view");
        await activeTab.ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        var backUrl = Page.Url;
        Assert.Contains("statusFilter=AwaitingApproval", backUrl, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AccountlessInvoiceUpload_SecurityScenarios()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();

        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);

        var storeId = user.StoreId;
        var uploadCode = $"CODE{Guid.NewGuid():N}"[..10];
        const string descriptionQuestion = "How many people were at the meetup?";

        await ConfigureAccountlessUploadSettings(storeId, uploadCode, descriptionQuestion);

        await GoToUrl($"/plugins/{storeId}/vendorpay/settings");
        await Page.WaitForSelectorAsync("#accountlessUploadLink");
        var accountlessLink = await Page.InputValueAsync("#accountlessUploadLink");
        Assert.False(string.IsNullOrWhiteSpace(accountlessLink));

        // Test 1: Email Collision - Active User
        var activeUserEmail = $"active-{RandomUtils.GetUInt256().ToString()[^10..]}@test.com";
        await GoToUrl($"/plugins/{storeId}/vendorpay/users/list");
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { Name = "Create User" }).ClickAsync();
        await Page.FillAsync("#Email", activeUserEmail);
        await Page.FillAsync("#Name", "Active User");
        await Page.FillAsync("#Password", "123456");
        await Page.FillAsync("#ConfirmPassword", "123456");
        await Page.Locator("#Create").ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        var activePage = await Page.Context.NewPageAsync();
        await AttemptAccountlessUpload(activePage, accountlessLink, uploadCode, activeUserEmail, "Collision Test", "bcrt1qaeqay34jh9y3j4q5qkavuj2evj439hj7nprlvs", descriptionQuestion);
        await AssertValidationError(activePage, "This email is registered. Please log in to upload invoices.");

        // Test 2: Email Collision - Pending User (Pending is default state for new users)
        var pendingUserEmail = $"pending-{RandomUtils.GetUInt256().ToString()[^10..]}@test.com";
        await GoToUrl($"/plugins/{storeId}/vendorpay/users/list");
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { Name = "Create User" }).ClickAsync();
        await Page.FillAsync("#Email", pendingUserEmail);
        await Page.FillAsync("#Name", "Pending User");
        await Page.FillAsync("#Password", "123456");
        await Page.FillAsync("#ConfirmPassword", "123456");
        await Page.Locator("#Create").ClickAsync();

        var pendingPage = await Page.Context.NewPageAsync();
        await AttemptAccountlessUpload(pendingPage, accountlessLink, uploadCode, pendingUserEmail, "Collision Test", "bcrt1q8eehdf2ye6jzyp2j5kaj04swu87f45e8lqv8yy", descriptionQuestion);
        await AssertValidationError(pendingPage, "This email is registered. Please log in to upload invoices.");

        // Test 3: Email Reuse - Accountless User (can upload multiple times)
        var accountlessEmail = $"accountless-{RandomUtils.GetUInt256().ToString()[^10..]}@test.com";
        var firstUploadPage = await Page.Context.NewPageAsync();
        await AttemptAccountlessUpload(firstUploadPage, accountlessLink, uploadCode, accountlessEmail, "John Doe", "bcrt1q6q7z54w9u8nxz2k322hzsfknn4u8g90khu5rct", descriptionQuestion);
        await AssertUploadSuccess(firstUploadPage);

        // Second upload with same email should also succeed (accountless users can upload multiple times)
        var secondUploadPage = await Page.Context.NewPageAsync();
        await AttemptAccountlessUpload(secondUploadPage, accountlessLink, uploadCode, accountlessEmail, "Jane Smith", "bcrt1qvdj727gddc4s2zdppz6f2d6wml4hkww6alj07v", descriptionQuestion);
        await AssertUploadSuccess(secondUploadPage);

        // Verify both invoices were created
        await GoToUrl($"/plugins/{storeId}/vendorpay/list");
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await Page.WaitForSelectorAsync("table.mass-action tbody");

        var johnDoeRow = Page.Locator("table.mass-action tbody tr.mass-action-row", new PageLocatorOptions { HasTextString = "John Doe" });
        Assert.True(await johnDoeRow.CountAsync() > 0, "First invoice with John Doe should exist");

        // Test 4: Email Collision - Disabled User (same as Active/Pending, cannot upload)
        var disabledUserEmail = $"disabled-{RandomUtils.GetUInt256().ToString()[^10..]}@test.com";
        await GoToUrl($"/plugins/{storeId}/vendorpay/users/list");
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { Name = "Create User" }).ClickAsync();
        await Page.FillAsync("#Email", disabledUserEmail);
        await Page.FillAsync("#Name", "Disabled User");
        await Page.FillAsync("#Password", "123456");
        await Page.FillAsync("#ConfirmPassword", "123456");
        await Page.Locator("#Create").ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        // Find the user row and click the dropdown toggle button
        var disabledUserRow = Page.Locator("tbody tr", new PageLocatorOptions { HasTextString = disabledUserEmail }).First;
        var toggleButton = disabledUserRow.Locator("button[id^='ToggleActions-']");
        await toggleButton.ClickAsync();

        // Click the Disable link in the dropdown
        var disableLink = disabledUserRow.Locator("a.dropdown-item", new LocatorLocatorOptions { HasTextString = "Disable" });
        await disableLink.ClickAsync();
        await Page.Locator("button[type='submit']").ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        // Disabled users are still registered users, so they should be rejected
        var disabledUserPage = await Page.Context.NewPageAsync();
        await AttemptAccountlessUpload(disabledUserPage, accountlessLink, uploadCode, disabledUserEmail, "Disabled User Test", "bcrt1q02yz4j0ttyjxjfx6yz4mlw40lat6c0xe9k5824", descriptionQuestion);
        await AssertValidationError(disabledUserPage, "This email is registered. Please log in to upload invoices.");

        // Test 6: Invalid Upload Code
        var invalidCodeEmail = $"invalid-{RandomUtils.GetUInt256().ToString()[^10..]}@test.com";
        var invalidCodePage = await Page.Context.NewPageAsync();
        await AttemptAccountlessUpload(invalidCodePage, accountlessLink, "WRONGCODE", invalidCodeEmail, "Invalid Code Test", "bcrt1qaeqay34jh9y3j4q5qkavuj2evj439hj7nprlvs", descriptionQuestion);
        await AssertValidationError(invalidCodePage, "Invalid upload code");

        // Test 7: Missing Security Answer (Description)
        var missingAnswerEmail = $"missing-{RandomUtils.GetUInt256().ToString()[^10..]}@test.com";
        var missingAnswerPage = await Page.Context.NewPageAsync();
        await missingAnswerPage.GotoAsync(accountlessLink);
        await missingAnswerPage.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        await missingAnswerPage.FillAsync("#UploadCode", uploadCode);
        await missingAnswerPage.FillAsync("#Name", "Missing Answer Test");
        await missingAnswerPage.FillAsync("#Email", missingAnswerEmail);
        await missingAnswerPage.FillAsync("#Destination", "bcrt1q8eehdf2ye6jzyp2j5kaj04swu87f45e8lqv8yy");
        await missingAnswerPage.FillAsync("#Amount", "25");
        await missingAnswerPage.FillAsync("#Currency", "USD");

        var submitButton = missingAnswerPage.Locator("button[type='submit']");
        await submitButton.ClickAsync();
        await Task.Delay(1000);

        await AssertValidationError(missingAnswerPage, "Description is required");

        // Test 8: Feature Disabled (404)
        await GoToUrl($"/plugins/{storeId}/vendorpay/settings");
        var accountlessToggle = Page.Locator("#accountlessUploadToggle");
        if (await accountlessToggle.IsCheckedAsync())
            await accountlessToggle.UncheckAsync();
        await Page.Locator("#Edit").ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        var disabledPage = await Page.Context.NewPageAsync();
        var response = await disabledPage.GotoAsync(accountlessLink);
        Assert.Equal(404, response.Status);
        await disabledPage.CloseAsync();
    }

    private async Task AttemptAccountlessUpload(IPage uploadPage, string accountlessLink, string uploadCode, string email, string name, string destination, string descriptionQuestion)
    {
        await uploadPage.GotoAsync(accountlessLink);
        await uploadPage.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
        await uploadPage.WaitForSelectorAsync($"text={descriptionQuestion}");

        await uploadPage.FillAsync("#UploadCode", uploadCode);
        await uploadPage.FillAsync("#Name", name);
        await uploadPage.FillAsync("#Email", email);
        await uploadPage.FillAsync("#Destination", destination);
        await uploadPage.FillAsync("#Amount", "25");
        await uploadPage.FillAsync("#Currency", "USD");
        await uploadPage.FillAsync("#Description", "Test description");

        var submitButton = uploadPage.Locator("button[type='submit']");
        await submitButton.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 10000 });
        await submitButton.ClickAsync();
        await Task.Delay(1000);
    }

    private async Task AssertValidationError(IPage uploadPage, string expectedError)
    {
        var validationErrors = uploadPage.Locator(".text-danger:visible");
        var errorCount = await validationErrors.CountAsync();
        Assert.True(errorCount > 0, $"Expected validation error but none found. Expected: {expectedError}");

        var errorText = await validationErrors.First.TextContentAsync();
        Assert.Contains(expectedError, errorText, StringComparison.OrdinalIgnoreCase);

        await uploadPage.CloseAsync();
    }

    private async Task AssertUploadSuccess(IPage uploadPage)
    {
        await uploadPage.WaitForSelectorAsync("h2:has-text('Invoice Uploaded Successfully!')");
        await uploadPage.CloseAsync();
    }

    private async Task CreateVendorPayUser(string category = null)
    {
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { Name = "Create User" }).ClickAsync();
        VendorPayUserName = "TestUser";
        VendorPayUserEmail = RandomUtils.GetUInt256().ToString().Substring(64 - 20) + "@a.com";
        await Page.FillAsync("#Email", VendorPayUserEmail);
        await Page.FillAsync("#Name", VendorPayUserName);
        await Page.FillAsync("#Password", "123456");
        await Page.FillAsync("#ConfirmPassword", "123456");
        if (category != null)
        {
            await SelectCategory(category);
        }
        await Page.Locator("#Create").ClickAsync();
    }

    private async Task SelectCategory(string category)
    {
        await Page.Locator(".ts-control input").ClickAsync();
        await Page.Locator(".ts-control input").FillAsync(category);
        var option = Page.Locator($".ts-dropdown-content .option", new PageLocatorOptions { HasTextString = category });
        if (await option.CountAsync() > 0)
        {
            await option.First.ClickAsync();
        }
        else
        {
            await Page.Locator(".ts-control input").PressAsync("Enter");
        }
    }

    private async Task CreateVendorPayInvoice(string destWallet)
    {
        var expectedSeverity = StatusMessageModel.StatusSeverity.Success;
        await Page.FillAsync("#Destination", destWallet);
        await Page.FillAsync("#Amount", "10");
        await Page.FillAsync("#Description", "Test Vendor pay Invoice creation");
        await Page.Locator("#Upload").ClickAsync();
        var invoiceCreationStatusText = (await FindAlertMessageAsync(expectedSeverity)).TextContentAsync();
        Assert.Equal("Invoice uploaded successfully", (await invoiceCreationStatusText)?.Trim());
    }

    // A fresh admin and store with one Vendor Pay invoice to a fresh address, so no
    // other test's payment can match it. Leaves the browser on the invoice list.
    private async Task<(string StoreId, BitcoinAddress Destination)> SetUpStoreWithInvoice()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        await MakeInvoiceFileUploadOptional();
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        var destination = new Key().GetAddress(ScriptPubKeyType.Segwit, Network.RegTest);
        await CreateVendorPayInvoice(destination.ToString());
        return (user.StoreId, destination);
    }

    // Selects the first invoice on the list and confirms Mark Paid with the given
    // txid and paid date (an ISO 8601 instant), each left empty when null. With
    // pressEnter, confirms by Enter in the txid field instead of the button.
    private async Task MarkFirstInvoicePaid(string? txId = null, string? paidOn = null, bool pressEnter = false)
    {
        await Page.Locator("tbody tr.mass-action-row").First.Locator("input.mass-action-select").CheckAsync();
        await Page.ClickAsync("#markpaid");
        await Page.Locator("#MarkPaidModal").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        if (paidOn is not null)
            await Page.EvaluateAsync("d => document.getElementById('MarkPaidDate')._flatpickr.setDate(d, true)", paidOn);
        if (txId is not null)
            await Page.FillAsync("#MarkPaidTxId", txId);
        if (pressEnter)
            await Page.PressAsync("#MarkPaidTxId", "Enter");
        else
            await Page.ClickAsync("#MarkPaidConfirm");
    }

    private record ReportRow(DateTimeOffset? TransactionDate, decimal? PaymentAmount, string? PaymentCurrency, bool PaidInWallet);

    // The Vendor Pay report row for txId, read from the JSON the Reporting page loads.
    private async Task<ReportRow?> VendorPayReportRow(string storeId, string txId, bool required = true)
    {
        var response = await Page.APIRequest.PostAsync(Link($"/stores/{storeId}/reports"), new APIRequestContextOptions
        {
            Headers = new Dictionary<string, string> { ["Accept"] = "application/json", ["Content-Type"] = "application/json" },
            Data = "{\"viewName\":\"Vendor Pay\"}"
        });
        Assert.True(response.Ok, $"Report request failed with {response.Status}");
        var report = JObject.Parse(await response.TextAsync());
        var fields = report["fields"]!.Select(f => (string)f["name"]!).ToList();
        var row = report["data"]!.Cast<JArray>().FirstOrDefault(r => (string?)r[fields.IndexOf("TransactionId")] == txId);
        if (row is null)
        {
            Assert.False(required, $"No Vendor Pay report row has TransactionId {txId}");
            return null;
        }

        var date = row[fields.IndexOf("TransactionDate")];
        var amount = row[fields.IndexOf("PaymentAmount")];
        return new ReportRow(
            date.Type == JTokenType.Null ? null : date.ToObject<DateTimeOffset>(),
            amount.Type == JTokenType.Null ? null : decimal.Parse((string)amount["v"]!, CultureInfo.InvariantCulture),
            (string?)row[fields.IndexOf("PaymentCurrency")],
            (bool)row[fields.IndexOf("PaidInWallet")]);
    }

    private async Task MakeInvoiceFileUploadOptional()
    {
        var storeId = Page.Url.Split('/')[4];
        await GoToUrl($"/plugins/{storeId}/vendorpay/settings");
        await Page.Locator("#MakeInvoiceFileOptional").CheckAsync();
        await Page.Locator("#Edit").ClickAsync();
        var expectedSeverity = StatusMessageModel.StatusSeverity.Success;
        var statusText = (await FindAlertMessageAsync(expectedSeverity)).TextContentAsync();
        Assert.Equal("Vendor pay settings updated successfully", (await statusText)?.Trim());
        // Navigate back to invoice list page
        await GoToUrl($"/plugins/{storeId}/vendorpay/list");
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
    }

    private async Task ConfigureAccountlessUploadSettings(string storeId, string uploadCode, string descriptionQuestion)
    {
        await GoToUrl($"/plugins/{storeId}/vendorpay/settings");

        var invoiceOptionalToggle = Page.Locator("#MakeInvoiceFileOptional");
        if (!await invoiceOptionalToggle.IsCheckedAsync())
            await invoiceOptionalToggle.CheckAsync();

        var accountlessToggle = Page.Locator("#accountlessUploadToggle");
        if (!await accountlessToggle.IsCheckedAsync())
            await accountlessToggle.CheckAsync();

        await Page.FillAsync("#UploadCode", uploadCode);
        await Page.FillAsync("#DescriptionTitle", descriptionQuestion);

        await Page.Locator("#Edit").ClickAsync();
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        var statusText = (await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success)).TextContentAsync();
        Assert.Equal("Vendor pay settings updated successfully", (await statusText)?.Trim());
    }

    [Fact]
    public async Task VendorPay_PayInvoices_ConversionAdjustment_AppliesOnePercent()
    {
        // Arrange: login and create a vendor user
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);

        // Ensure wallet is set up to avoid 404 on wallet send page and to surface the status alert
        await GoToUrl($"/stores/{user.StoreId}/onchain/BTC");
        await AddDerivationScheme();
        // Return to Vendor Pay list to continue the flow

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();

        // Navigate to list and ensure upload file is optional
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        await MakeInvoiceFileUploadOptional();

        // 1) Baseline (no adjustment)
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await CreateVendorPayInvoice("bcrt1q57aydcw3l7pssaxwz2s3lw4n95qfcnnj6lqyk0");
        var baselineStatus = await PayFirstInvoiceAndGetStatusMessage();
        var baselineDisplayedRate = ExtractFirstDisplayedRate(baselineStatus);

        // 2) Enable +1% adjustment
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        await EnableFiatConversionAdjustment(1);

        // Create another invoice and pay again
        var adjustedStatus = await PayFirstInvoiceAndGetStatusMessage();
        var adjustedDisplayedRate = ExtractFirstDisplayedRate(adjustedStatus);

        // Because the display shows USD per BTC (1 / effectiveRate), increasing BTC by 1% reduces the displayed value by ~1%.
        Assert.True(adjustedDisplayedRate < baselineDisplayedRate,
            $"Expected displayed rate to decrease after +1% BTC adjustment. Before: {baselineDisplayedRate}, After: {adjustedDisplayedRate}. Status: '{adjustedStatus}'");

        var relativeDrop = (baselineDisplayedRate - adjustedDisplayedRate) / baselineDisplayedRate;
        // Allow some tolerance due to rounding in the displayed rate (ceil to 2 decimals)
        Assert.True(relativeDrop > 0.005m && relativeDrop < 0.02m,
            $"Expected ~1% decrease; actual change: {relativeDrop * 100m:F2}% (Before: {baselineDisplayedRate}, After: {adjustedDisplayedRate})");

        async Task EnableFiatConversionAdjustment(double percent)
        {
            var storeId = Page.Url.Split('/')[4];
            await GoToUrl($"/plugins/{storeId}/vendorpay/settings");
            await Page.Locator("#InvoiceFiatConversionAdjustment").CheckAsync();
            await Page.FillAsync("#InvoiceFiatConversionAdjustmentPercentage", percent.ToString());
            await Page.Locator("#Edit").ClickAsync();
            var statusText = (await FindAlertMessageAsync()).TextContentAsync();
            Assert.Equal("Vendor pay settings updated successfully", (await statusText)?.Trim());
            // Navigate back to invoice list page
            await GoToUrl($"/plugins/{storeId}/vendorpay/list");
            await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        }

        async Task<string> PayFirstInvoiceAndGetStatusMessage()
        {
            // Select the first invoice row and click Pay Invoices
            var firstRowCheckbox = Page.Locator("tbody tr.mass-action-row").First.Locator("input.mass-action-select");
            await firstRowCheckbox.CheckAsync();
            await Page.ClickAsync("#payinvoices");
            await Page.WaitForURLAsync(new Regex("/wallets/.+/send", RegexOptions.IgnoreCase), new PageWaitForURLOptions { Timeout = 15000 });

            // The action redirects to the wallet send page where the TempData status is shown
            var alert = await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Info);
            var text = (await alert.TextContentAsync())?.Trim() ?? string.Empty;
            return text;
        }

        static decimal ExtractFirstDisplayedRate(string statusText)
        {
            // Example: "Vendor Pay on 2025-08-14 for 1 invoices. BTC/USD:100000"
            var m = Regex.Match(statusText ?? string.Empty, @"BTC\/[A-Z]{3}:(?<rate>[0-9]+(?:\.[0-9]+)?)");
            Assert.True(m.Success, $"Could not find displayed rate in status: '{statusText}'");
            return decimal.Parse(m.Groups["rate"].Value, CultureInfo.InvariantCulture);
        }
    }

    // End-to-end Stonewall split payout: enabling the setting exposes the extra-addresses
    // field on the upload form, and paying a batch splits each invoice into equal chunk
    // outputs across the vendor's addresses, plus one sender-controlled decoy output per
    // split invoice at the same amount. Here a 1 BTC invoice with one extra address
    // batched with a plain 0.5 BTC invoice produces four uniform 0.5 BTC BIP21 outputs:
    // two to the first vendor's addresses, one to the second vendor, one decoy back to
    // the store's own wallet.
    [Fact]
    public async Task VendorPay_Stonewall_SplitPayout_EmitsUniformChunkOutputs()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);

        // Wallet must be provisioned so the WalletSend target renders.
        await GoToUrl($"/stores/{user.StoreId}/onchain/BTC");
        await AddDerivationScheme();

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();

        // The extra-addresses field is hidden while Stonewall is off.
        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/upload");
        Assert.False(await Page.Locator("#ExtraAddresses").IsVisibleAsync());

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/settings");
        await Page.Locator("#MakeInvoiceFileOptional").CheckAsync();
        await Page.Locator("#StonewallEnabled").CheckAsync();
        await Page.FillAsync("#StonewallDecoyMinOutputs", "2");
        await Page.FillAsync("#StonewallDecoyMaxOutputs", "1");
        await Page.Locator("#Edit").ClickAsync();
        var settingsStatus = await (await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success)).TextContentAsync();
        Assert.Equal("Vendor pay settings updated successfully", settingsStatus?.Trim());

        string NewAddress() => new Key().PubKey.WitHash.GetAddress(Network.RegTest).ToString();
        var destA = NewAddress();
        var extraA = NewAddress();
        var destB = NewAddress();

        async Task UploadInvoice(string destination, string amount, string extraAddresses)
        {
            await GoToUrl($"/plugins/{user.StoreId}/vendorpay/upload");
            Assert.True(await Page.Locator("#ExtraAddresses").IsVisibleAsync());
            await Page.FillAsync("#Destination", destination);
            if (extraAddresses != null)
                await Page.FillAsync("#ExtraAddresses", extraAddresses);
            await Page.FillAsync("#Amount", amount);
            await Page.FillAsync("#Currency", "BTC");
            await Page.Locator("#Upload").ClickAsync();
            var uploadStatus = await (await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Success)).TextContentAsync();
            Assert.Equal("Invoice uploaded successfully", uploadStatus?.Trim());
        }

        await UploadInvoice(destA, "1", extraA);
        await UploadInvoice(destB, "0.5", null);

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        var checkboxes = Page.Locator("tbody input.mass-action-select");
        Assert.Equal(2, await checkboxes.CountAsync());
        for (var i = 0; i < 2; i++)
            await checkboxes.Nth(i).CheckAsync();

        await Page.ClickAsync("#payinvoices");
        await Page.WaitForURLAsync(new Regex("/wallets/.+/send", RegexOptions.IgnoreCase), new PageWaitForURLOptions { Timeout = 15000 });

        // The redirect carries one bip21 query param per output: 3 vendor chunks
        // plus 1 sender-controlled decoy at the same amount.
        var bip21s = Regex.Matches(Page.Url, "bip21=([^&]+)")
            .Select(m => Uri.UnescapeDataString(m.Groups[1].Value)).ToList();
        Assert.Equal(4, bip21s.Count);
        foreach (var bip21 in bip21s)
        {
            var amount = Regex.Match(bip21, "amount=([0-9.]+)").Groups[1].Value;
            Assert.Equal("0.5", amount);
        }
        var paidAddresses = bip21s.Select(b => Regex.Match(b, "bitcoin:([^?]+)").Groups[1].Value).ToHashSet();
        Assert.Equal(4, paidAddresses.Count);
        Assert.True(paidAddresses.IsSupersetOf(new[] { destA, extraA, destB }));
        var decoyAddress = paidAddresses.Except(new[] { destA, extraA, destB }).Single();
        var decoyBip21 = Uri.UnescapeDataString(bip21s.Single(b => b.Contains(decoyAddress)));
        Assert.Contains("Stonewall decoy", decoyBip21);

        // The operator sees the split hint on the wallet send page.
        var alert = await (await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Info)).TextContentAsync();
        Assert.Contains("Stonewall is on", alert);
    }

    // Regression for the Error 404 on pay-invoices flow. UIWalletsController on the
    // BTCPay side lives inside [Area(WalletsPlugin.Area)] since the wallet UI was
    // moved into a plugin/area; if the RedirectToActionResult on the pay-invoices
    // handler omits the area route value, MVC cannot resolve the target route and
    // the redirect lands on a 404 page.
    [Fact]
    public async Task PayInvoices_RedirectResolves_ToWalletSendPage()
    {
        await InitializePlaywright(ServerTester);
        var user = ServerTester.NewAccount();
        await user.GrantAccessAsync();
        await user.MakeAdmin();
        await GoToUrl("/login");
        await LogIn(user.RegisterDetails.Email, user.RegisterDetails.Password);

        // Wallet must be provisioned so the WalletSend target renders.
        await GoToUrl($"/stores/{user.StoreId}/onchain/BTC");
        await AddDerivationScheme();

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/users/list");
        await CreateVendorPayUser();

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        await MakeInvoiceFileUploadOptional();
        await Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { NameString = "Admin Upload Invoice" }).ClickAsync();
        await CreateVendorPayInvoice("bcrt1qzyzvsqjqn9xzzdgcqhp8c2k9fm5x2napw00v9d");

        await GoToUrl($"/plugins/{user.StoreId}/vendorpay/list");
        var firstRowCheckbox = Page.Locator("tbody tr.mass-action-row").First.Locator("input.mass-action-select");
        await firstRowCheckbox.CheckAsync();

        var walletSendPattern = new Regex("/wallets/.+/send", RegexOptions.IgnoreCase);
        var landingResponse = await Page.RunAndWaitForResponseAsync(
            async () => { await Page.ClickAsync("#payinvoices"); },
            response => walletSendPattern.IsMatch(response.Url) && response.Request.Method == "GET");

        Assert.Equal(200, landingResponse.Status);
        Assert.Matches(walletSendPattern, Page.Url);

        var alert = await FindAlertMessageAsync(StatusMessageModel.StatusSeverity.Info);
        var alertText = (await alert.TextContentAsync())?.Trim();
        Assert.Contains("invoices", alertText, StringComparison.OrdinalIgnoreCase);
    }
}
