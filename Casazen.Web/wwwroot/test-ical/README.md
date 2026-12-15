# iCal test feeds

This directory ships without feeds. For a manual check, place a synthetic iCalendar file named `<propertyId>.ics` here before starting the API. The [static file middleware](../../Platform/DependencyInjection/StorageExtensions.cs) serves the file at `GET /test-ical/<propertyId>.ics`. The ID is part of the filename. A missing file returns no calendar.

Use HTTPS for import sync. Keep real booking data out of this public directory and remove temporary feeds after testing. To test parsing without hosting a feed, run `dotnet test Casazen.Tests --filter FullyQualifiedName~ICalFeedParserTests` from the repository root.

[CasaZen project documentation](../../../docs/README.md)
