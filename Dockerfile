# syntax=docker/dockerfile:1.7
# One multi-stage Dockerfile for every .NET host; choose the project with --build-arg APP=<ProjectName>.
#   build:   full SDK, restore cached per project, Release publish
#   runtime: Ubuntu chiseled ASP.NET image (distroless: no shell, no package manager), non-root uid 1654
ARG DOTNET_VERSION=10.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
ARG APP
ARG TARGETARCH
WORKDIR /src
# Publish for the target RID only: keeps a single librdkafka native binary instead of one per OS/CPU (~90 MB saved).
RUN case "$TARGETARCH" in arm64) echo linux-arm64 ;; *) echo linux-x64 ;; esac > /tmp/rid
# Optional: trust an extra CA during restore (TLS-intercepting corporate proxies). No effect when the secret is absent.
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -f /run/secrets/extra_ca ]; then cp /run/secrets/extra_ca /usr/local/share/ca-certificates/extra-ca.crt && update-ca-certificates; fi
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/UrlShortener.Domain/UrlShortener.Domain.csproj src/UrlShortener.Domain/
COPY src/UrlShortener.Application/UrlShortener.Application.csproj src/UrlShortener.Application/
COPY src/UrlShortener.Infrastructure/UrlShortener.Infrastructure.csproj src/UrlShortener.Infrastructure/
COPY src/UrlShortener.ServiceDefaults/UrlShortener.ServiceDefaults.csproj src/UrlShortener.ServiceDefaults/
COPY src/UrlShortener.Redirect.Host/UrlShortener.Redirect.Host.csproj src/UrlShortener.Redirect.Host/
COPY src/UrlShortener.Api.Host/UrlShortener.Api.Host.csproj src/UrlShortener.Api.Host/
COPY src/UrlShortener.Analytics.Worker/UrlShortener.Analytics.Worker.csproj src/UrlShortener.Analytics.Worker/
COPY src/UrlShortener.Edge.Emulator/UrlShortener.Edge.Emulator.csproj src/UrlShortener.Edge.Emulator/
COPY src/UrlShortener.Init/UrlShortener.Init.csproj src/UrlShortener.Init/
RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet restore src/${APP}/${APP}.csproj -r $(cat /tmp/rid)
COPY src/ src/
RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet publish src/${APP}/${APP}.csproj -c Release -o /app --no-restore -r $(cat /tmp/rid) --self-contained false \
      -p:UseAppHost=false -p:EntryProject=${APP} -p:DebugType=none -p:GenerateDocumentationFile=false

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION}-noble-chiseled AS runtime
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=1 \
    DOTNET_GCDynamicAdaptationMode=1
USER 1654
EXPOSE 8080
# Self-probe (the app performs an HTTP GET on its own readiness endpoint); chiseled images have no curl.
HEALTHCHECK --interval=10s --timeout=5s --start-period=20s --retries=3 CMD ["dotnet", "app.dll", "--probe"]
ENTRYPOINT ["dotnet", "app.dll"]
