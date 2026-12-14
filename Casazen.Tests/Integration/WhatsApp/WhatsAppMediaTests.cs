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
using Casazen.Tests.Unit.Services;
using Casazen.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class WhatsAppMediaTests
{
    private const string Contact = "393330000020";

    [PostgresFact]
    public async Task StoreAndOpen_PhotoAndDocumentOfASupplier_AreCopiedFromMetaAndServedToTheHost()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = HostScopeScenario.NewOrg("Agency", "whatsapp-media");
        db.Orgs.Add(org);
        await db.SaveChangesAsync();
        var scope = new HostScope(org.Id);
        var options = Options.Create(new WhatsAppHubOptions
        {
            AppSecret = "app-secret",
            VerifyToken = "verify",
            Numbers = { ["123"] = new WhatsAppHubNumber { OrgId = org.Id, DisplayNumber = "+390001", AccessToken = "token" } },
        });
        var index = new Mock<ICrmContactIndex>();
        index.Setup(x => x.Hash(It.IsAny<string>())).Returns((string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))));
        var meta = new Meta();
        using var http = new HttpClient(meta) { BaseAddress = new Uri("https://graph.facebook.com/") };
        var directory = new WhatsAppNumberDirectory(db, options, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            new WhatsAppManagementClient(http, options), TimeProvider.System);
        var chat = new WhatsAppChatService(db, directory, index.Object, new WhatsAppTextClient(http, options), TimeProvider.System);
        var processor = new WhatsAppWebhookProcessor(chat);
        var storage = new MemoryStorage();
        var media = new WhatsAppMediaService(db, directory, new WhatsAppMediaClient(http, options), storage, NullLogger<WhatsAppMediaService>.Instance);
        var ct = CancellationToken.None;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            @object = "whatsapp_business_account",
            entry = new[] { new { changes = new[] { new { field = "messages", value = new {
                metadata = new { phone_number_id = "123" },
                messages = new object[]
                {
                    new { from = Contact, id = "wamid.photo", timestamp = now, type = "image", image = new { id = "9001", mime_type = "image/jpeg", caption = "Lavoro finito" } },
                    new { from = Contact, id = "wamid.doc", timestamp = now, type = "document", document = new { id = "9002", mime_type = "application/pdf", filename = "preventivo.pdf" } },
                    new { from = Contact, id = "wamid.video", timestamp = now, type = "video", video = new { id = "9003", mime_type = "video/mp4" } },
                },
            } } } } },
        });

        var pending = await processor.ProcessAsync(payload, ct);
        Assert.Equal(3, pending.Count);
        Assert.Empty(await processor.ProcessAsync(payload, ct));

        var rows = await db.WhatsAppMessages.IgnoreQueryFilters().AsNoTracking().OrderBy(m => m.MediaId).ToListAsync(ct);
        Assert.Equal(new[] { "image", "document", "video" }, rows.Select(m => m.MediaKind).ToArray());
        Assert.Equal("Lavoro finito", rows[0].Text);
        Assert.Equal(string.Empty, rows[1].Text);

        Assert.Equal(WhatsAppMediaOutcome.Downloaded, await media.StoreAsync(rows[0].Id, ct));
        Assert.Equal(WhatsAppMediaOutcome.Downloaded, await media.StoreAsync(rows[0].Id, ct));
        Assert.Equal(1, meta.Downloads);

        var photo = await media.OpenAsync(scope, rows[0].ThreadId, rows[0].Id, ct);
        Assert.True(photo.Inline);
        Assert.Equal("image/jpeg", photo.ContentType);
        Assert.Equal(Meta.Bytes("9001"), await ReadAsync(photo.Content));

        var document = await media.OpenAsync(scope, rows[1].ThreadId, rows[1].Id, ct);
        Assert.False(document.Inline);
        Assert.Equal("preventivo.pdf", document.FileName);

        var video = await media.OpenAsync(scope, rows[2].ThreadId, rows[2].Id, ct);
        Assert.True(video.Inline);
        Assert.Equal("video/mp4", video.ContentType);

        var view = await chat.GetForHostAsync(scope, new MessageThreadKey(MessageThreadSource.WhatsApp, rows[0].ThreadId), ct);
        Assert.Contains(view.Messages, m => m.AttachmentKind == "document" && m.AttachmentFileName == "preventivo.pdf" && m.AttachmentContentType == "application/pdf");

        await Assert.ThrowsAsync<NotFoundException>(() => media.OpenAsync(new HostScope(Guid.NewGuid()), rows[0].ThreadId, rows[0].Id, ct));
        await Assert.ThrowsAsync<NotFoundException>(() => media.OpenAsync(new HostScope(org.Id, GrantedToUserId: "restricted"), rows[0].ThreadId, rows[0].Id, ct));
    }

    [Fact]
    public async Task Receive_SignedBody_IsQueuedAndAnsweredAtOnce()
    {
        var options = Options.Create(new WhatsAppHubOptions { AppSecret = "app-secret", VerifyToken = "verify" });
        var queue = new Mock<IWhatsAppWebhookQueue>();
        var hooks = new WhatsAppWebhookController(options, queue.Object);
        var bytes = "{\"object\":\"whatsapp_business_account\"}"u8.ToArray();
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(bytes);
        ctx.Request.Headers["X-Hub-Signature-256"] = "sha256=" + Convert.ToHexString(HMACSHA256.HashData("app-secret"u8, bytes));
        hooks.ControllerContext = new ControllerContext { HttpContext = ctx };

        Assert.IsType<OkResult>(await hooks.Receive(CancellationToken.None));
        queue.Verify(q => q.EnqueueAsync(It.Is<byte[]>(b => b.SequenceEqual(bytes)), It.IsAny<CancellationToken>()), Times.Once);

        ctx.Request.Body = new MemoryStream(bytes);
        ctx.Request.Headers["X-Hub-Signature-256"] = "sha256=" + new string('0', 64);
        Assert.IsType<UnauthorizedResult>(await hooks.Receive(CancellationToken.None));
        queue.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("https://lookaside.fbsbx.com/whatsapp_business/attachments/?mid=1", true)]
    [InlineData("https://evil.example.com/file", false)]
    [InlineData("http://lookaside.fbsbx.com/file", false)]
    [InlineData("https://lookaside.fbsbx.com.evil.com/file", false)]
    [InlineData("https://user:pw@lookaside.fbsbx.com/file", false)]
    public void IsMetaMediaAddress_OnlyMetaHostsOverHttps(string address, bool expected) =>
        Assert.Equal(expected, WhatsAppMediaClient.IsMetaMediaAddress(address, out _));

    private static async Task<byte[]> ReadAsync(Stream stream)
    {
        await using (stream)
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            return copy.ToArray();
        }
    }

    private sealed class Meta : HttpMessageHandler
    {
        internal int Downloads { get; private set; }

        internal static byte[] Bytes(string id) => Encoding.UTF8.GetBytes("file-" + id);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Bearer token", request.Headers.Authorization?.ToString());
            var uri = request.RequestUri!;
            if (uri.Host == "graph.facebook.com")
            {
                var id = uri.AbsolutePath.Split('/')[^1];
                var mime = id switch { "9001" => "image/jpeg", "9002" => "application/pdf", _ => "video/mp4" };
                var json = JsonSerializer.Serialize(new { url = $"https://lookaside.fbsbx.com/whatsapp_business/attachments/?mid={id}", mime_type = mime, id });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }
            Assert.Equal("lookaside.fbsbx.com", uri.Host);
            Downloads++;
            var mid = uri.Query.Split('=')[^1];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Bytes(mid)) });
        }
    }

    private sealed class MemoryStorage : IFileStorage
    {
        private readonly Dictionary<string, byte[]> files = [];

        public async Task PutAsync(StorageBucket bucket, string key, Stream content, string contentType, CancellationToken cancellationToken = default)
        {
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            files[$"{bucket}/{key}"] = copy.ToArray();
        }

        public Task<Stream?> OpenReadAsync(StorageBucket bucket, string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(files.TryGetValue($"{bucket}/{key}", out var bytes) ? new MemoryStream(bytes) : null);

        public Task<bool> ExistsAsync(StorageBucket bucket, string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(files.ContainsKey($"{bucket}/{key}"));

        public Task DeleteAsync(StorageBucket bucket, string key, CancellationToken cancellationToken = default)
        {
            files.Remove($"{bucket}/{key}");
            return Task.CompletedTask;
        }

        public string GetPublicUrl(string key) => throw new NotSupportedException();

        public string? TryGetPublicKey(string url) => null;

        public Task<Uri?> GetSignedReadUrlAsync(string key, TimeSpan lifetime, string? downloadFileName, CancellationToken cancellationToken = default) =>
            Task.FromResult<Uri?>(null);
    }
}
