#!/bin/sh
if [ "$RAILWAY_ENVIRONMENT_NAME" = "test" ] && [ -n "$DemoCleaning__SupplierId" ] && [ "$(date +%s)" -lt "1797871820" ] && mkdir /tmp/demo-cleaning-once; then
    timeout 90 dotnet Casazen.Web.dll demo:complete-cleanings || echo "Test cleaning fixture did not finish"
fi
exec dotnet Casazen.Web.dll
