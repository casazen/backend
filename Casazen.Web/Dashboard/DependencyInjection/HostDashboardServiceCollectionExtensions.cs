using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Dashboard.Reports;
using Casazen.Infrastructure.Services;

namespace Casazen.Web.Extensions;

public static class HostDashboardServiceCollectionExtensions
{
    public static IServiceCollection AddCasazenHostDashboardServices(this IServiceCollection services)
    {
        services.AddScoped<IHostDashboardService, HostDashboardService>();
        services.AddScoped<IHostCollectionsReportService, HostCollectionsReportService>();
        services.AddScoped<IChannelCommissionSettingsProvider, Casazen.Infrastructure.Octorate.ChannelCommissionSettingsProvider>();
        services.AddScoped<IChannelCostsReportService, ChannelCostsReportService>();
        services.AddScoped<IReportSuiteReader, ReportSuiteReader>();
        services.AddScoped<IReportCommissionReader, ReportCommissionReader>();
        services.AddScoped<IReportForwardReader, ReportForwardReader>();
        services.AddScoped<IReportOverviewService, ReportOverviewService>();
        services.AddScoped<IReportRevenueService, ReportRevenueService>();
        services.AddScoped<IReportOccupancyService, ReportOccupancyService>();
        services.AddScoped<IReportChannelsService, ReportChannelsService>();
        services.AddScoped<IReportAgencyShareReader, UnavailableAgencyShareReader>();
        services.AddScoped<IReportRatingsReader, UnavailableRatingsReader>();
        services.AddScoped<IHostTodayService, HostTodayService>();
        services.AddScoped<IComplianceMissingService, ComplianceMissingService>();
        services.AddScoped<IHostCalendarService, HostCalendarService>();
        services.AddScoped<IBookingSearchService, BookingSearchService>();
        services.AddScoped<IBookingTimelineService, BookingTimelineService>();
        services.AddScoped<IPaymentListService, PaymentListService>();
        services.AddScoped<Casazen.Core.Payments.Contracts.IPaymentReceivablesService, Casazen.Infrastructure.Payments.Services.PaymentReceivablesService>();
        services.AddScoped<Casazen.Core.Cleaning.Contracts.IBookingCleaningAssignmentService, Casazen.Infrastructure.Cleaning.Services.BookingCleaningAssignmentService>();
        services.AddScoped<IOtaManager, OtaManager>();
        services.AddScoped<IPaymentService, PaymentService>();

        return services;
    }
}
