using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Dashboard.Reports;
using Casazen.Web.Dashboard.Jobs;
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
        services.AddScoped<ReportMarginsService>();
        services.AddScoped<IReportMarginsService>(sp => sp.GetRequiredService<ReportMarginsService>());
        services.AddScoped<IReportAgencyShareReader>(sp => sp.GetRequiredService<ReportMarginsService>());
        services.AddScoped<ReportGuestsService>();
        services.AddScoped<IReportGuestsService>(sp => sp.GetRequiredService<ReportGuestsService>());
        services.AddScoped<IReportRatingsReader>(sp => sp.GetRequiredService<ReportGuestsService>());
        services.AddScoped<IReportCollectionsService, ReportCollectionsService>();
        services.AddScoped<IReportOperationsService, ReportOperationsService>();
        services.AddScoped<IReportOwnersService, ReportOwnersService>();
        services.AddScoped<IReportFilesService, ReportFilesService>();
        services.AddScoped<ReportEmailDocument>();
        services.AddScoped<IReportEmailService, ReportEmailService>();
        services.AddScoped<ReportEmailJob>();
        services.AddScoped<IHostTodayService, HostTodayService>();
        services.AddScoped<Casazen.Core.Dashboard.Contracts.IWorkLogService, Casazen.Infrastructure.Dashboard.Services.WorkLogService>();
        services.AddScoped<IComplianceMissingService, ComplianceMissingService>();
        services.AddScoped<IHostCalendarService, HostCalendarService>();
        services.AddScoped<IBookingSearchService, BookingSearchService>();
        services.AddScoped<IBookingTimelineService, BookingTimelineService>();
        services.AddScoped<IPaymentListService, PaymentListService>();
        services.AddScoped<Casazen.Core.Payments.Contracts.IPaymentReceivablesService, Casazen.Infrastructure.Payments.Services.PaymentReceivablesService>();
        services.AddScoped<Casazen.Core.Cleaning.Contracts.IBookingCleaningAssignmentService, Casazen.Infrastructure.Cleaning.Services.BookingCleaningAssignmentService>();
        services.AddScoped<Casazen.Core.Cleaning.Contracts.IBookingCleaningScheduleService, Casazen.Infrastructure.Cleaning.Services.BookingCleaningScheduleService>();
        services.AddScoped<IOtaManager, OtaManager>();
        services.AddScoped<IPaymentService, PaymentService>();

        return services;
    }
}
