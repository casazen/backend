using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Messages;
using Casazen.Tests.Unit.Services;
using Casazen.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class WhatsAppHubTests
{
    [PostgresFact]
    public async Task BothInitiatorsAndBusinessAppEchoesShareOneChatPerNumberAndContact()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = HostScopeScenario.NewOrg("Agency", "whatsapp-test");
        db.Orgs.Add(org);
        await db.SaveChangesAsync();
        var scope = new HostScope(org.Id);
        var number = new WhatsAppHubNumber { OrgId = org.Id, DisplayNumber = "+390001", AccessToken = "test", OpeningTemplate = "hello", OpeningText = "Ciao!" };
        var options = Options.Create(new WhatsAppHubOptions
        {
            AppSecret = "app-secret",
            VerifyToken = "verify",
            Numbers = { ["123"] = number,
            ["456"] = new WhatsAppHubNumber { OrgId = org.Id, DisplayNumber = "+390002", AccessToken = "test" } }
        });
        var index = new Mock<ICrmContactIndex>();
        index.Setup(x => x.Hash(It.IsAny<string>())).Returns((string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))));
        var graph = new Graph();
        using var http = new HttpClient(graph) { BaseAddress = new Uri("https://graph.facebook.com/") };
        var directory = new WhatsAppNumberDirectory(db, options, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), new WhatsAppManagementClient(http, options), TimeProvider.System);
        var chat = new WhatsAppChatService(db, directory, index.Object, new WhatsAppTextClient(http, options), TimeProvider.System);
        var hooks = new WhatsAppWebhookController(options, new InlineQueue(new WhatsAppWebhookProcessor(chat)));
        Assert.IsType<UnauthorizedResult>(hooks.Verify("subscribe", "wrong", "1234"));
        Assert.Equal("1234", Assert.IsType<ContentResult>(hooks.Verify("subscribe", "verify", "1234")).Content);

        const string contact = "393330000001";
        var ct = CancellationToken.None;
        var opening = await chat.StartAsync(scope, "123", "+" + contact, "first-key", ct);
        var key = opening.ThreadKey!.Value;
        Assert.Equal(OtaMessageDeliveryState.Sent, opening.State);
        Assert.True((await chat.StartAsync(scope, "123", "+" + contact, "first-key", ct)).Replayed);
        Assert.Throws<FormatException>(() => MessageThreadKey.Parse("wa:invalid"));
        Assert.Equal(key, MessageThreadKey.Parse(key.ToString()));
        await Assert.ThrowsAsync<DomainConflictException>(() => chat.ReplyAsync(scope, key, "outside-window", "Salve", ct));

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var inbound = new { from = contact, id = "wamid.in", timestamp = now, type = "text", text = new { body = "Domanda" } };
        object Event(string field, object value) => new { @object = "whatsapp_business_account", entry = new[] { new { changes = new[] { new { field, value } } } } };
        async Task<IActionResult> Deliver(object envelope, bool signed = true)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope);
            var ctx = new DefaultHttpContext();
            ctx.Request.Body = new MemoryStream(bytes);
            if (signed) ctx.Request.Headers["X-Hub-Signature-256"] = "sha256=" + Convert.ToHexString(HMACSHA256.HashData("app-secret"u8, bytes));
            hooks.ControllerContext = new ControllerContext { HttpContext = ctx };
            return await hooks.Receive(ct);
        }

        var payload = Event("messages", new { metadata = new { phone_number_id = "123" }, messages = new[] { inbound } });
        Assert.IsType<UnauthorizedResult>(await Deliver(payload, false));
        Assert.IsType<OkResult>(await Deliver(payload));
        Assert.IsType<OkResult>(await Deliver(payload));
        var echo = Event("smb_message_echoes", new
        {
            metadata = new { phone_number_id = "123" },
            message_echoes = new[] { new { to = contact, id = "wamid.echo", timestamp = now, type = "text", text = new { body = "Dall’app" } } }
        });
        await Deliver(Event("messages", new
        {
            metadata = new { phone_number_id = "123" },
            statuses = new[] {
            new { recipient_id = contact, id = "wamid.echo", timestamp = now, status = "sent" } }
        }));
        await Deliver(echo);
        var history = Event("history", new
        {
            metadata = new { phone_number_id = "123" },
            history = new[] { new {
            threads = new[] { new { id = "+" + contact, messages = new[] { new { from = contact, id = "wamid.old",
                timestamp = DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeSeconds(), type = "text", text = new { body = "Dallo storico" },
                history_context = new { status = "READ" } } } } } } }
        });
        await Deliver(history);
        await Deliver(history);
        // A delivery update without callback data for a CasaZen send must not create an extra message.
        await Deliver(Event("messages", new
        {
            metadata = new { phone_number_id = "123" },
            statuses = new[] {
            new { recipient_id = contact, id = "wamid.out.1", timestamp = now, status = "delivered" } }
        }));
        var reply = await chat.ReplyAsync(scope, key, "reply-key", "Risposta", ct);
        Assert.Equal(OtaMessageDeliveryState.Sent, reply.State);
        Assert.Equal(new[] { "template", "text" }, graph.Types);

        await Deliver(Event("messages", new { metadata = new { phone_number_id = "456" }, messages = new[] { inbound } }));
        var hub = MessageHubTestKit.Service(db, flags: new Casazen.Tests.Unit.Services.TestFeatureFlags(Casazen.Core.Features.FeatureFlags.WhatsAppHub));
        var page = await hub.ListAsync(scope, new MessageHubFilter(), 1, 20);
        Assert.Equal(2, page.TotalCount);
        Assert.All(page.Items, row => { Assert.Null(row.PropertyId); Assert.False(row.Unassigned); Assert.Equal(MessageHubChannel.WhatsApp, row.Channel); });
        Assert.Equal(2, page.Items.Select(row => row.BusinessNumber).Distinct().Count());
        var view = await chat.GetForHostAsync(scope, key, ct);
        Assert.Equal(1, view.UnreadCount);
        Assert.Equal(5, view.Messages.Count);
        Assert.Equal("Dallo storico", view.Messages[0].Text);
        Assert.Contains(view.Messages, m => m.Text == "Dall’app" && m.Direction == OtaMessageDirection.Outbound);
        Assert.Equal(4, (await chat.EarlierAsync(scope, key.Id, view.Messages[^1].Id, ct)).Count);
        Assert.Equal(0, (await chat.MarkReadAsync(scope, key, ct)).UnreadCount);
        Assert.Empty((await hub.ListAsync(new HostScope(Guid.NewGuid()), new(), 1, 20)).Items);
        await Assert.ThrowsAsync<NotFoundException>(() => chat.GetForHostAsync(new HostScope(org.Id, GrantedToUserId: "restricted"), key, ct));
    }

    private sealed class InlineQueue(WhatsAppWebhookProcessor processor) : IWhatsAppWebhookQueue
    {
        public async Task EnqueueAsync(byte[] body, CancellationToken ct) => await processor.ProcessAsync(body, ct);
    }

    private sealed class Graph : HttpMessageHandler
    {
        internal List<string> Types { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/v22.0/123/messages", request.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Types.Add(json.RootElement.GetProperty("type").GetString()!);
            Assert.StartsWith("cz:", json.RootElement.GetProperty("biz_opaque_callback_data").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { messages = new[] { new { id = $"wamid.out.{Types.Count}" } } })) };
        }
    }
}
