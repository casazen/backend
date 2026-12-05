using System.Reflection;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Email;

/// <summary>FD-13 (A4-20): emails are delivered by a Hangfire job, never inside the request.</summary>
public class EmailQueueTests
{
    private static readonly EmailContent Content = new("Oggetto", "<p>Ciao</p>");

    [Fact]
    public void Enqueue_ConfiguredProvider_CreatesDeliveryJobWithMessage()
    {
        var client = new Mock<IBackgroundJobClient>();
        client.Setup(c => c.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("job-1");
        var queue = new HangfireEmailQueue(client.Object, EmailTestHelpers.ConfiguredEmail(), NullLogger<HangfireEmailQueue>.Instance);

        var queued = queue.Enqueue(" host@example.com ", Content, "template-x");

        Assert.True(queued);
        client.Verify(
            c => c.Create(
                It.Is<Job>(job =>
                    job.Type == typeof(EmailDeliveryJob)
                    && job.Method.Name == nameof(EmailDeliveryJob.SendAsync)
                    && (string)job.Args[0] == "host@example.com"
                    && (string)job.Args[1] == Content.Subject
                    && (string)job.Args[2] == Content.HtmlBody
                    && (string)job.Args[3] == "template-x"),
                It.IsAny<EnqueuedState>()),
            Times.Once);
    }

    [Fact]
    public void Enqueue_EmailThatCarriesACheckInLink_CreatesTheJobThatRecordsItsOutcome()
    {
        var client = new Mock<IBackgroundJobClient>();
        client.Setup(c => c.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("job-1");
        var queue = new HangfireEmailQueue(client.Object, EmailTestHelpers.ConfiguredEmail(), NullLogger<HangfireEmailQueue>.Instance);
        var bookingId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var withLink = Content with
        {
            CheckInLink = new CheckInLinkEmail(bookingId, sessionId),
        };

        var queued = queue.Enqueue(" guest@example.com ", withLink, "template-x");

        Assert.True(queued);
        client.Verify(
            c => c.Create(
                It.Is<Job>(job =>
                    job.Type == typeof(BookingConfirmationEmailJob)
                    && job.Method.Name == nameof(BookingConfirmationEmailJob.SendAsync)
                    && (string)job.Args[0] == "guest@example.com"
                    && (string)job.Args[1] == Content.Subject
                    && (string)job.Args[2] == Content.HtmlBody
                    && (string)job.Args[3] == "template-x"
                    && (Guid)job.Args[4] == bookingId
                    && (Guid)job.Args[5] == sessionId
                    && (int)job.Args[6] == 1),
                It.IsAny<EnqueuedState>()),
            Times.Once);
    }

    [Fact]
    public void ConfirmationJob_RetryPolicy_DeletesJobAfterLastAttemptSoTheLinkIsNotKept()
    {
        var retry = typeof(BookingConfirmationEmailJob)
            .GetMethod(nameof(BookingConfirmationEmailJob.SendAsync))!
            .GetCustomAttribute<AutomaticRetryAttribute>();

        Assert.NotNull(retry);
        Assert.Equal(AttemptsExceededAction.Delete, retry.OnAttemptsExceeded);
    }

    [Fact]
    public void Enqueue_ProviderNotConfigured_SkipsWithoutCreatingJob()
    {
        var client = new Mock<IBackgroundJobClient>(MockBehavior.Strict);
        var queue = new HangfireEmailQueue(
            client.Object, Options.Create(new EmailOptions()), NullLogger<HangfireEmailQueue>.Instance);

        Assert.False(queue.Enqueue("host@example.com", Content, "template-x"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Enqueue_NoRecipient_SkipsWithoutCreatingJob(string? to)
    {
        var client = new Mock<IBackgroundJobClient>(MockBehavior.Strict);
        var queue = new HangfireEmailQueue(client.Object, EmailTestHelpers.ConfiguredEmail(), NullLogger<HangfireEmailQueue>.Instance);

        Assert.False(queue.Enqueue(to, Content, "template-x"));
    }

    [Fact]
    public void Enqueue_StorageFailure_ReturnsFalseInsteadOfThrowing()
    {
        var client = new Mock<IBackgroundJobClient>();
        client.Setup(c => c.Create(It.IsAny<Job>(), It.IsAny<IState>())).Throws(new InvalidOperationException("storage down"));
        var queue = new HangfireEmailQueue(client.Object, EmailTestHelpers.ConfiguredEmail(), NullLogger<HangfireEmailQueue>.Instance);

        Assert.False(queue.Enqueue("host@example.com", Content, "template-x"));
    }

    [Fact]
    public async Task SendAsync_TransientProviderFailure_ThrowsSoHangfireRetries()
    {
        var job = CreateJob(new EmailSendResult(false, "RateLimitExceeded", IsTransient: true));

        await Assert.ThrowsAsync<EmailDeliveryException>(() => job.SendAsync("a@b.it", "s", "<p>h</p>", "t"));
    }

    [Theory]
    [MemberData(nameof(FinalResults))]
    public async Task SendAsync_SentSkippedOrPermanentFailure_CompletesWithoutRetry(EmailSendResult result)
    {
        var job = CreateJob(result);

        await job.SendAsync("a@b.it", "s", "<p>h</p>", "t");
    }

    public static TheoryData<EmailSendResult> FinalResults => new()
    {
        EmailSendResult.Sent(),
        EmailSendResult.NotConfigured(),
        new EmailSendResult(false, "InvalidFromAddress", IsTransient: false),
    };

    [Fact]
    public void Enqueue_EmailWithUnsubscribeHeaders_CreatesTheJobThatCarriesThem()
    {
        var client = new Mock<IBackgroundJobClient>();
        client.Setup(c => c.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("job-1");
        var queue = new HangfireEmailQueue(client.Object, EmailTestHelpers.ConfiguredEmail(), NullLogger<HangfireEmailQueue>.Instance);
        var promotional = Content with
        {
            ReplyTo = " host@casa.example ",
            FromName = "Villa Rosa",
            Headers = new Dictionary<string, string> { ["List-Unsubscribe"] = "<https://api.example/u>", ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click" },
            IdempotencyKey = "guest-message/abc",
        };

        Assert.True(queue.Enqueue("guest@casa.example", promotional, "template-x"));

        client.Verify(
            c => c.Create(
                It.Is<Job>(job =>
                    job.Type == typeof(EmailDeliveryJob)
                    && job.Method.Name == nameof(EmailDeliveryJob.SendWithHeadersAsync)
                    && (string)job.Args[4] == "host@casa.example"
                    && (string)job.Args[5] == "Villa Rosa"
                    && ((Dictionary<string, string>)job.Args[6])["List-Unsubscribe-Post"] == "List-Unsubscribe=One-Click"
                    && (string)job.Args[7] == "guest-message/abc"),
                It.IsAny<EnqueuedState>()),
            Times.Once);
    }

    [Fact]
    public async Task SendWithHeadersAsync_HandsTheHeadersTheReplyAddressAndTheSenderNameToTheProvider()
    {
        var emailService = new Mock<IEmailService>();
        var headers = new Dictionary<string, string> { ["List-Unsubscribe"] = "<https://api.example/u>" };
        emailService
            .Setup(s => s.SendEmailWithHeadersAsync("guest@casa.example", "Oggetto", "<p>Ciao</p>", headers, "host@casa.example", "Villa Rosa", "guest-message/abc"))
            .ReturnsAsync(EmailSendResult.Sent());
        var job = new EmailDeliveryJob(emailService.Object, NullLogger<EmailDeliveryJob>.Instance);

        await job.SendWithHeadersAsync("guest@casa.example", "Oggetto", "<p>Ciao</p>", "template-x", "host@casa.example", "Villa Rosa", headers, "guest-message/abc");

        emailService.Verify(s => s.SendEmailWithHeadersAsync("guest@casa.example", "Oggetto", "<p>Ciao</p>", headers, "host@casa.example", "Villa Rosa", "guest-message/abc"), Times.Once);
        var retry = typeof(EmailDeliveryJob).GetMethod(nameof(EmailDeliveryJob.SendWithHeadersAsync))!.GetCustomAttribute<AutomaticRetryAttribute>();
        Assert.NotNull(retry);
        Assert.Equal(AttemptsExceededAction.Delete, retry.OnAttemptsExceeded);
    }

    [Fact]
    public void Enqueue_PromotionalEmailWithoutUnsubscribeHeaders_StillCarriesTheIdempotencyKey()
    {
        var client = new Mock<IBackgroundJobClient>();
        client.Setup(c => c.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("job-1");
        var queue = new HangfireEmailQueue(client.Object, EmailTestHelpers.ConfiguredEmail(), NullLogger<HangfireEmailQueue>.Instance);
        var promotional = Content with
        {
            ReplyTo = "host@casa.example",
            FromName = "Villa Rosa",
            Headers = new Dictionary<string, string>(),
            IdempotencyKey = "guest-message/abc",
        };

        Assert.True(queue.Enqueue("guest@casa.example", promotional, "template-x"));

        client.Verify(
            c => c.Create(
                It.Is<Job>(job =>
                    job.Type == typeof(EmailDeliveryJob)
                    && job.Method.Name == nameof(EmailDeliveryJob.SendWithHeadersAsync)
                    && ((Dictionary<string, string>)job.Args[6]).Count == 0
                    && (string)job.Args[7] == "guest-message/abc"),
                It.IsAny<EnqueuedState>()),
            Times.Once);
    }

    [Fact]
    public void SendAsync_RetryPolicy_DeletesJobAfterLastAttemptSoRecipientDataIsNotKept()
    {
        var retry = typeof(EmailDeliveryJob)
            .GetMethod(nameof(EmailDeliveryJob.SendAsync))!
            .GetCustomAttribute<AutomaticRetryAttribute>();

        Assert.NotNull(retry);
        Assert.Equal(EmailDeliveryJob.MaxAttempts, retry.Attempts);
        Assert.Equal(AttemptsExceededAction.Delete, retry.OnAttemptsExceeded);
    }

    private static EmailDeliveryJob CreateJob(EmailSendResult result)
    {
        var emailService = new Mock<IEmailService>();
        emailService
            .Setup(s => s.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(result);
        return new EmailDeliveryJob(emailService.Object, NullLogger<EmailDeliveryJob>.Instance);
    }
}
