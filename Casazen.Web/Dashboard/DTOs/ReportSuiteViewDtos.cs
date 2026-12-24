using Casazen.Core.Dashboard.Reports;

namespace Casazen.Web.Dashboard.DTOs;

public sealed record ReportOverviewDto(ReportSuiteFrameDto Frame, ReportOverview Overview);

public sealed record ReportRevenueDto(ReportSuiteFrameDto Frame, ReportRevenue Revenue);

public sealed record ReportOccupancyDto(ReportSuiteFrameDto Frame, ReportOccupancy Occupancy);

public sealed record ReportChannelsDto(ReportSuiteFrameDto Frame, ReportChannels Channels);
