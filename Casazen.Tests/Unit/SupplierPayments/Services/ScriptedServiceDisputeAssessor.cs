using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;

namespace Casazen.Tests.Unit.Services;

public sealed class ScriptedServiceDisputeAssessor : IServiceDisputeAssessor
{
    public ServiceDisputeAiAssessment Next { get; set; } = ServiceDisputeAiAssessment.NotAvailable;

    public List<ServiceDisputeCase> Cases { get; } = [];

    public Task<ServiceDisputeAiAssessment> AssessAsync(ServiceDisputeCase dispute, CancellationToken cancellationToken = default)
    {
        Cases.Add(dispute);
        return Task.FromResult(Next);
    }
}
