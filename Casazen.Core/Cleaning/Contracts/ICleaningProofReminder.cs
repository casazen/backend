namespace Casazen.Core.Cleaning.Contracts;

public interface ICleaningProofReminder
{
    /// <summary>Asks the supplier to add the photos and close the job. The caller has already checked the job is of orgId and still open.</summary>
    Task AskAsync(Guid orgId, Guid serviceRequestId, CancellationToken cancellationToken = default);
}
