using Casazen.Core.Dashboard.Reports;

namespace Casazen.Web.Dashboard.DTOs;

public sealed record ReportMarginsDto(ReportSuiteFrameDto Frame, ReportMarginsView View);

public sealed record ReportCollectionsDto(ReportSuiteFrameDto Frame, ReportCollectionsView View);

public sealed record ReportGuestsDto(ReportSuiteFrameDto Frame, ReportGuestsView View);

public sealed record ReportOperationsDto(ReportSuiteFrameDto Frame, ReportOperationsView View);

public sealed record ReportOwnersDto(ReportSuiteFrameDto Frame, ReportOwnersView View);

public sealed record ReportFilesDto(ReportSuiteFrameDto Frame, ReportFilesView View);
