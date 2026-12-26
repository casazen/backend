using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>The business of a case, open and paid, with its owner. It exists only in the schema of the round.</summary>
internal static class EvaluationWorkspace
{
    public static Task<AgentScene> OpenAsync(EvaluationStage stage, EvaluationBusiness business, CancellationToken ct)
    {
        var today = stage.Clock.BeginDay();
        return OpenAsync(stage.Services, stage.Clock, stage.Clock.MoveTo, today, business, ct);
    }

    public static async Task<AgentScene> OpenAsync(IServiceProvider provider, TimeProvider clock, Action<DateTime> moveTo, DateOnly today, EvaluationBusiness business, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var key = Guid.NewGuid().ToString("N");
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var org = new Org
        {
            Name = "Prova TEST",
            DisplayName = "Prova TEST",
            Slug = $"evaluation-{key}"[..40],
            ContactEmail = $"host-{key}@example.com",
            IsActive = true,
        };
        business.Buy(org);
        var owner = new User
        {
            Id = $"evaluation|{key}",
            Email = org.ContactEmail,
            FirstName = "Titolare",
            LastName = "TEST",
            Role = UserRole.PropertyOwner,
            OrgId = org.Id,
            IsActive = true,
        };
        db.Orgs.Add(org);
        db.Users.Add(owner);
        db.ConsentRecords.AddRange(Onboard(owner, org.Id, now, services.GetRequiredService<ILegalDocumentService>()));
        await db.SaveChangesAsync(ct);
        await services.GetRequiredService<IUserContextMembershipService>().GrantAsync(owner.Id, [UserRole.PropertyOwner]);
        await services.GetRequiredService<IOrgMembershipService>().EnsureOwnerAsync(owner.Id, org.Id);
        return new AgentScene(provider, clock, moveTo, today, org.Id, owner.Id);
    }

    public static IEnumerable<ConsentRecord> Onboard(User user, Guid orgId, DateTime now, ILegalDocumentService legal)
    {
        user.OnboardingCompletedAt = now;
        ConsentRecord Accepts(ConsentType type, string version) => new() { UserId = user.Id, OrgId = orgId, Type = type, Version = version };
        return
        [
            Accepts(ConsentType.Tos, legal.GetTos().Version), Accepts(ConsentType.Privacy, legal.GetPrivacy().Version), Accepts(ConsentType.Dpa, legal.GetDpa().Version),
            Accepts(ConsentType.SubprocessorsAck, legal.GetSubprocessors().Version),
        ];
    }
}
