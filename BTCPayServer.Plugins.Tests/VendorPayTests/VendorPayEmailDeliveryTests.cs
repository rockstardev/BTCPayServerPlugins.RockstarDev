using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Configuration;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.Emails.Services;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Controllers;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Data;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Data.Models;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Logic;
using BTCPayServer.RockstarDev.Plugins.VendorPay.Services;
using BTCPayServer.RockstarDev.Plugins.VendorPay.ViewModels;
using BTCPayServer.Services;
using BTCPayServer.Services.Stores;
using BTCPayServer.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;
using Newtonsoft.Json;
using Npgsql;
using Xunit;

namespace BTCPayServer.Plugins.Tests.VendorPayTests;

// Real controller/service/database paths and a loopback-only SMTP peer. CI's
// PluginSecurityTest step supplies PostgreSQL; no browser, wallet or mail relay.
[Trait("Category", "PluginSecurityTest")]
public class VendorPayEmailDeliveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedInvitationReportsFailureWithoutCreatingPendingRecords(bool rejectAfterData)
    {
        await using var f = await Fixture.Create();
        f.Smtp.RejectAfterData = rejectAfterData;
        f.Smtp.RejectRecipient = rejectAfterData ? null : "vendor@example.invalid";
        var controller = f.Controller();

        Assert.IsType<ViewResult>(await controller.Create(f.InvitationModel()));
        Assert.False(controller.ModelState.IsValid);
        Assert.Null(controller.TempData.GetStatusMessageModel());
        await using var db = f.Plugins.CreateContext();
        Assert.Empty(await db.PayrollUsers.ToListAsync());
        Assert.Empty(await db.PayrollInvitations.ToListAsync());
        Assert.Empty(f.SentEvents);
    }

    [Fact]
    public async Task AcceptedInvitationPersistsTheEmailedTokenAndReportsSuccess()
    {
        await using var f = await Fixture.Create();
        var controller = f.Controller();
        Assert.IsType<RedirectToActionResult>(await controller.Create(f.InvitationModel()));
        Assert.Equal(StatusMessageModel.StatusSeverity.Success, controller.TempData.GetStatusMessageModel().Severity);

        await using var db = f.Plugins.CreateContext();
        var invitation = await db.PayrollInvitations.SingleAsync();
        Assert.Equal(VendorPayUserState.Pending, (await db.PayrollUsers.SingleAsync()).State);
        var message = Assert.Single(f.Smtp.Messages);
        Assert.Equal("sender@example.invalid", message.From.Mailboxes.Single().Address);
        Assert.Equal("vendor@example.invalid", message.To.Mailboxes.Single().Address);
        Assert.Equal("Invitation", message.Subject);
        Assert.Contains("Hello Vendor at Email fixture", message.TextBody);
        Assert.Contains(invitation.Token, message.TextBody);
        Assert.Single(f.SentEvents);
        Assert.True(await f.InvitationIsUsable(invitation.Token));
    }

    [Fact]
    public async Task RejectedResendPreservesThePreviouslyUsableLinkAndExpiry()
    {
        await using var f = await Fixture.Create();
        var old = await f.SeedInvitation();
        f.Smtp.RejectRecipient = "vendor@example.invalid";
        var controller = f.Controller();
        await controller.ResendInvitation(Fixture.StoreId, old.Id);

        Assert.Equal(StatusMessageModel.StatusSeverity.Error, controller.TempData.GetStatusMessageModel().Severity);
        await using var db = f.Plugins.CreateContext();
        var current = await db.PayrollInvitations.SingleAsync();
        Assert.Equal(old.Token, current.Token);
        Assert.Equal(old.CreatedAt, current.CreatedAt);
        Assert.True(await f.InvitationIsUsable(old.Token));
        Assert.Empty(f.SentEvents);
    }

    [Fact]
    public async Task AcceptedResendReplacesTheTokenWithTheEmailedLink()
    {
        await using var f = await Fixture.Create();
        var old = await f.SeedInvitation();
        var controller = f.Controller();
        await controller.ResendInvitation(Fixture.StoreId, old.Id);

        Assert.Equal(StatusMessageModel.StatusSeverity.Success, controller.TempData.GetStatusMessageModel().Severity);
        await using var db = f.Plugins.CreateContext();
        var current = await db.PayrollInvitations.SingleAsync();
        Assert.NotEqual(old.Token, current.Token);
        Assert.True(current.CreatedAt > old.CreatedAt);
        Assert.Contains(current.Token, Assert.Single(f.Smtp.Messages).TextBody);
        Assert.False(await f.InvitationIsUsable(old.Token));
        Assert.True(await f.InvitationIsUsable(current.Token));
    }

    [Fact]
    public async Task MissingInvitationDoesNotSendAnUnusableReplacementLink()
    {
        await using var f = await Fixture.Create();
        var user = f.User("vendor");
        user.State = VendorPayUserState.Pending;
        await using (var db = f.Plugins.CreateContext())
        {
            db.PayrollUsers.Add(user);
            await db.SaveChangesAsync();
        }

        var controller = f.Controller();
        await controller.ResendInvitation(Fixture.StoreId, user.Id);
        Assert.Equal(StatusMessageModel.StatusSeverity.Error, controller.TempData.GetStatusMessageModel().Severity);
        Assert.Equal(0, f.Smtp.RecipientAttempts);
        Assert.Empty(f.SentEvents);
        await using var current = f.Plugins.CreateContext();
        Assert.Empty(await current.PayrollInvitations.ToListAsync());
    }

    [Fact]
    public async Task RejectedReminderRemainsEligibleWhileAcceptedRecipientIsNotRepeated()
    {
        await using var f = await Fixture.Create();
        await using (var db = f.Plugins.CreateContext())
        {
            db.PayrollUsers.AddRange(f.User("accepted"), f.User("rejected"));
            await db.SaveChangesAsync();
        }
        f.Smtp.RejectRecipient = "rejected@example.invalid";
        await f.RunReminders();
        await using (var db = f.Plugins.CreateContext())
        {
            var users = await db.PayrollUsers.ToDictionaryAsync(u => u.Name);
            Assert.Equal(DateTime.UtcNow.Date, users["accepted"].LastReminderSent);
            Assert.Null(users["rejected"].LastReminderSent);
        }
        Assert.Single(f.Smtp.Messages);
        Assert.Single(f.SentEvents);

        f.Smtp.RejectRecipient = null;
        await f.RunReminders();
        Assert.Equal(2, f.Smtp.Messages.Count);
        Assert.Equal(2, f.SentEvents.Count);
        Assert.Equal(3, f.Smtp.RecipientAttempts);
        await using (var db = f.Plugins.CreateContext())
            Assert.All(await db.PayrollUsers.ToListAsync(), u => Assert.Equal(DateTime.UtcNow.Date, u.LastReminderSent));
        await f.RunReminders();
        Assert.Equal(3, f.Smtp.RecipientAttempts);
    }

    [Fact]
    public async Task PaidInvoiceBatchContinuesAfterRejectedRecipientAndOnlyPublishesAcceptedEvents()
    {
        await using var f = await Fixture.Create();
        f.Smtp.RejectRecipient = "rejected@example.invalid";
        var invoices = new[] { "first", "rejected", "last" }.Select(name => new PayrollInvoice
        {
            Id = name, User = f.User(name), PaidAt = DateTimeOffset.UtcNow
        }).ToList();
        await f.Service.SendSuccessfulInvoicePaymentEmail(invoices);
        Assert.Equal(new[] { "first@example.invalid", "last@example.invalid" },
            f.Smtp.Messages.Select(m => m.To.Mailboxes.Single().Address));
        Assert.Equal(3, f.Smtp.RecipientAttempts);
        Assert.Equal(2, f.SentEvents.Count);
        Assert.All(f.SentEvents, e => Assert.Equal("2.0.0 Captured locally", e.ServerResponse));
    }

    [Fact]
    public async Task MissingEmailConfigurationDoesNotReportInvitationSuccess()
    {
        await using var f = await Fixture.Create();
        f.SetEmailSettings(new EmailSettings());
        var controller = f.Controller();
        Assert.IsType<ViewResult>(await controller.Create(f.InvitationModel()));
        Assert.False(controller.ModelState.IsValid);
        await using var db = f.Plugins.CreateContext();
        Assert.Empty(await db.PayrollInvitations.ToListAsync());
        Assert.Empty(await db.PayrollUsers.ToListAsync());
        Assert.Equal(0, f.Smtp.RecipientAttempts);
    }

    [Fact]
    public async Task ConnectionFailureDoesNotPersistInvitationOrReportSuccess()
    {
        await using var f = await Fixture.Create();
        f.Smtp.RejectGreeting = true;
        var controller = f.Controller();
        Assert.IsType<ViewResult>(await controller.Create(f.InvitationModel()));
        Assert.False(controller.ModelState.IsValid);
        await using var db = f.Plugins.CreateContext();
        Assert.Empty(await db.PayrollInvitations.ToListAsync());
        Assert.Empty(await db.PayrollUsers.ToListAsync());
        Assert.Empty(f.SentEvents);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public const string StoreId = "email-fixture";
        private readonly ApplicationDbContextFactory _core;
        private readonly MemoryCache _cache = new(new MemoryCacheOptions());
        private readonly Logs _logs = new();
        private readonly EventAggregator _events;
        private readonly IDisposable _subscription;
        public PluginDbContextFactory Plugins { get; }
        public EmailService Service { get; }
        public SmtpPeer Smtp { get; } = new();
        public ConcurrentQueue<EmailSentEvent> SentEvents { get; } = new();
        private readonly VendorPayStoreSetting _settings = new()
        {
            EmailReminders = true, EmailRemindersSubject = "Reminder",
            EmailRemindersBody = "Reminder for {Name}", VendorPayPublicLink = "https://example.invalid/vendorpay",
            EmailOnInvoicePaid = true, EmailOnInvoicePaidSubject = "Paid",
            EmailOnInvoicePaidBody = "Paid invoice for {Name}",
            UserInviteEmailSubject = "Invitation", UserInviteEmailBody = "Hello {Name} at {StoreName}: {VendorPayRegisterLink}"
        };

        private Fixture()
        {
            var connection = new NpgsqlConnectionStringBuilder(
                Environment.GetEnvironmentVariable("TESTS_POSTGRES") ?? ServerTester.DefaultConnectionString)
            {
                Database = "vendorpay_email_" + Guid.NewGuid().ToString("N")
            };
            var options = Options.Create(new DatabaseOptions { ConnectionString = connection.ConnectionString });
            _core = new ApplicationDbContextFactory(options, NullLoggerFactory.Instance);
            Plugins = new PluginDbContextFactory(options);
            _events = new EventAggregator(_logs);
            _subscription = _events.Subscribe<EmailSentEvent>((_, e) => SentEvents.Enqueue(e));
            SetEmailSettings(new EmailSettings { Server = "127.0.0.1", Port = Smtp.Port, From = "sender@example.invalid" });
            var settings = new SettingsRepository(_core, _events, _cache);
            var stores = new StoreRepository(_core, new JsonSerializerSettings(), _events, settings);
            var factory = new EmailSenderFactory(null!, settings, _events, new TestPolicies(), stores, new BTCPayServerOptions(), _logs);
            Service = new EmailService(factory, _logs, stores, Plugins, _events, null!, null!);
        }

        public static async Task<Fixture> Create()
        {
            var f = new Fixture();
            try
            {
                await using (var db = f._core.CreateContext())
                {
                    await db.Database.EnsureCreatedAsync();
                    db.Stores.Add(new StoreData { Id = StoreId, StoreName = "Email fixture" });
                    await db.SaveChangesAsync();
                }
                await using (var db = f.Plugins.CreateContext())
                    await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
                await f.Plugins.SetSettingAsync(StoreId, f._settings);
                return f;
            }
            catch
            {
                await f.DisposeAsync();
                throw;
            }
        }

        public void SetEmailSettings(EmailSettings settings) =>
            _cache.Set("SettingsRepository_" + typeof(EmailSettings).FullName, JsonConvert.SerializeObject(settings));

        public PayrollUser User(string name) => new()
        {
            Id = Guid.NewGuid().ToString(), StoreId = StoreId, Name = name, Email = name + "@example.invalid",
            State = VendorPayUserState.Active, EmailReminder = DateTime.UtcNow.Day.ToString()
        };

        public VendorPayUserCreateViewModel InvitationModel() => new()
        {
            Name = "Vendor", Email = "vendor@example.invalid", SendRegistrationEmailInviteToUser = true,
            UserInviteEmailSubject = _settings.UserInviteEmailSubject, UserInviteEmailBody = _settings.UserInviteEmailBody
        };

        public VendorPayUserController Controller()
        {
            var context = new DefaultHttpContext();
            context.Request.Scheme = "https";
            context.SetStoreData(new StoreData { Id = StoreId, StoreName = "Email fixture" });
            var controller = new VendorPayUserController(Plugins, null!, Service, null!, null!)
            {
                ControllerContext = new ControllerContext { HttpContext = context },
                TempData = new TempDataDictionary(context, new MemoryTempData())
            };
            controller.Url = new InvitationUrl(controller.ControllerContext);
            return controller;
        }

        public async Task<PayrollInvitation> SeedInvitation()
        {
            await using var db = Plugins.CreateContext();
            var user = User("vendor"); user.State = VendorPayUserState.Pending;
            db.PayrollUsers.Add(user);
            db.PayrollInvitations.Add(new PayrollInvitation
            {
                Id = user.Id, StoreId = StoreId, Name = user.Name, Email = user.Email,
                Token = "old-test-token", CreatedAt = DateTime.UtcNow.AddDays(-2)
            });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            return await db.PayrollInvitations.SingleAsync();
        }

        public async Task<bool> InvitationIsUsable(string token)
        {
            var controller = new PublicController(_core, Plugins, null!, null!, null!, null!, null!, Service,
                NullLogger<PublicController>.Instance);
            var view = Assert.IsType<ViewResult>(await controller.AcceptInvitation(StoreId, token));
            var model = Assert.IsType<AcceptInvitationRequestViewModel>(view.Model);
            return controller.ModelState.IsValid && model.Email == "vendor@example.invalid";
        }

        public async Task RunReminders()
        {
            var reminders = new VendorPayEmailReminderService(Service, _events, Plugins, _logs);
            var method = typeof(VendorPayEmailReminderService).GetMethod("HandleEmailReminders", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await ((Task)method.Invoke(reminders, new object[] { StoreId, _settings })!).WaitAsync(TimeSpan.FromSeconds(20));
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var db = _core.CreateContext();
                await db.Database.EnsureDeletedAsync();
            }
            finally
            {
                _subscription.Dispose(); _events.Dispose(); _cache.Dispose();
                await Smtp.DisposeAsync();
            }
        }
    }

    private sealed class TestPolicies : ISettingsAccessor<PoliciesSettings>
    {
        public PoliciesSettings Settings { get; } = new();
    }

    private sealed class MemoryTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class InvitationUrl(ActionContext context) : IUrlHelper
    {
        public ActionContext ActionContext => context;
        public string? Action(UrlActionContext actionContext) =>
            "https://example.invalid/invitation/" + new Microsoft.AspNetCore.Routing.RouteValueDictionary(actionContext.Values)["Token"];
        public string? Content(string? contentPath) => contentPath;
        public bool IsLocalUrl(string? url) => false;
        public string? Link(string? routeName, object? values) => throw new NotSupportedException();
        public string? RouteUrl(UrlRouteContext routeContext) => throw new NotSupportedException();
    }

    private sealed class SmtpPeer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cancel = new(TimeSpan.FromMinutes(2));
        private readonly Task _server;
        public string? RejectRecipient;
        public bool RejectAfterData;
        public bool RejectGreeting;
        public int RecipientAttempts;
        public ConcurrentQueue<MimeMessage> Messages { get; } = new();
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public SmtpPeer()
        {
            _listener.Start();
            _server = Run();
        }

        private async Task Run()
        {
            while (!_cancel.IsCancellationRequested)
            {
                using var peer = await _listener.AcceptTcpClientAsync(_cancel.Token);
                await using var stream = peer.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
                    { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync(RejectGreeting ? "554 Unavailable" : "220 localhost test peer");
                if (RejectGreeting) continue;
                while (await reader.ReadLineAsync(_cancel.Token) is { } line)
                {
                    var command = line.Split(' ', 2)[0].ToUpperInvariant();
                    if (command is "EHLO" or "HELO" or "MAIL" or "RSET")
                        await writer.WriteLineAsync("250 OK");
                    else if (command == "RCPT")
                    {
                        Interlocked.Increment(ref RecipientAttempts);
                        await writer.WriteLineAsync(RejectRecipient != null && line.Contains(RejectRecipient)
                            ? "550 5.1.1 Deliberate rejection" : "250 OK");
                    }
                    else if (command == "DATA")
                    {
                        await writer.WriteLineAsync("354 End with dot");
                        var data = new StringBuilder();
                        while (await reader.ReadLineAsync(_cancel.Token) is { } part && part != ".")
                            data.Append(part.StartsWith("..") ? part[1..] : part).Append("\r\n");
                        if (!RejectAfterData)
                        {
                            using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(data.ToString()));
                            Messages.Enqueue(MimeMessage.Load(bytes));
                        }
                        await writer.WriteLineAsync(RejectAfterData ? "554 5.7.1 Message rejected" : "250 2.0.0 Captured locally");
                    }
                    else if (command == "QUIT")
                    {
                        await writer.WriteLineAsync("221 Bye");
                        break;
                    }
                    else throw new InvalidOperationException("Unexpected fixture SMTP command: " + command);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cancel.Cancel();
            try { await _server.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (_cancel.IsCancellationRequested) { }
            finally { _listener.Stop(); _cancel.Dispose(); }
        }
    }
}
