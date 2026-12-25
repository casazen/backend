# The service of the isolated browser, apart from the API. The context is the root of the repository:
#   docker build -f Casazen.BrowserHost/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS publish
WORKDIR /src
COPY ["Directory.Build.props", "./"]
COPY ["Casazen.BrowserHost/Casazen.BrowserHost.csproj", "Casazen.BrowserHost/"]
RUN dotnet restore "Casazen.BrowserHost/Casazen.BrowserHost.csproj" -r linux-x64
COPY . .
RUN dotnet publish "Casazen.BrowserHost/Casazen.BrowserHost.csproj" -c Release -r linux-x64 --self-contained --no-restore -o /app/publish

# Debian and not the image of .NET: on Ubuntu the chromium package only installs a snap, that does not work in a container.
FROM debian:trixie-slim
RUN apt-get update \
    && apt-get install -y --no-install-recommends chromium chromium-sandbox fonts-liberation libssl3t64 ca-certificates tini \
    && rm -rf /var/lib/apt/lists/* \
    && useradd --create-home --shell /usr/sbin/nologin browser
WORKDIR /app
COPY --from=publish /app/publish .

# Both families: the private network of Railway speaks IPv6.
ENV ASPNETCORE_URLS=http://[::]:8080
EXPOSE 8080
USER browser

# Chromium leaves children behind: somebody has to collect them.
ENTRYPOINT ["/usr/bin/tini", "--", "/app/Casazen.BrowserHost"]
