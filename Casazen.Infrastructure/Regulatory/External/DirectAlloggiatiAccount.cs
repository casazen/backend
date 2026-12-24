using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.External;

public sealed record AlloggiatiTransportEnvironment(bool Live);

public sealed class DirectAlloggiatiAccount(AppDbContext db, DirectAlloggiatiSoap soap,
    AlloggiatiTransportEnvironment environment, TimeProvider clock) : IDirectAlloggiatiAccount
{
    private const string AlloggiatiAccountUnreachableCode = "alloggiati_unreachable";

    public async Task<QuesturaAccountCheck> CheckAsync(Guid propertyId, CancellationToken ct)
    {
        if (!environment.Live)
            return QuesturaAccountCheck.NotVerifiable;
        if (await VerifyAsync(propertyId, ct))
            return QuesturaAccountCheck.Verified;

        var code = await db.PropertyQuesturaCredentials.AsNoTracking()
            .Where(c => c.PropertyId == propertyId)
            .Select(c => c.LastVerificationCode)
            .FirstOrDefaultAsync(ct);
        return code == AlloggiatiAccountUnreachableCode ? QuesturaAccountCheck.Unreachable : QuesturaAccountCheck.Refused;
    }

    public async Task<bool> VerifyAsync(Guid propertyId, CancellationToken ct)
    {
        if (!environment.Live) return false;
        var account = await db.PropertyQuesturaCredentials.AsNoTracking().SingleOrDefaultAsync(c => c.PropertyId == propertyId, ct);
        if (account == null) return false;
        bool verified;
        var failure = "alloggiati_authentication_failed";
        try
        {
            var token = await soap.TokenAsync(account, ct);
            verified = await soap.VerifyAsync(account, token, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or InvalidDataException or System.Xml.XmlException)
        {
            verified = false;
            if (ex is not InvalidDataException)
                failure = AlloggiatiAccountUnreachableCode;
        }
        var written = await db.PropertyQuesturaCredentials.Where(c => c.Id == account.Id && c.UpdatedAt == account.UpdatedAt && c.CredentialVersion == account.CredentialVersion)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.LastVerificationOk, verified)
                .SetProperty(c => c.LastVerifiedAt, clock.GetUtcNow().UtcDateTime)
                .SetProperty(c => c.LastVerificationCode, verified ? "verified" : failure), ct);
        return verified && written == 1;
    }
}
