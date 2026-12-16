# syntax=docker/dockerfile:1
# Build context: repository root.   docker build -f src/EnterpriseRag.API/Dockerfile -t enterprise-rag-api:local .
#
# Pinned base images (verified on MCR 2026-12-16): SDK 11.0.101 satisfies global.json (11.0.100, rollForward latestFeature).
# Bump the tag (and optionally append @sha256:<digest>) deliberately; do not use floating "latest".
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0.101
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:11.0.1

FROM ${SDK_IMAGE} AS build
WORKDIR /src
# Restore layer: only files that affect dependency resolution, so source edits do not invalidate it.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/EnterpriseRag.API/EnterpriseRag.API.csproj src/EnterpriseRag.API/
COPY src/EnterpriseRag.Application/EnterpriseRag.Application.csproj src/EnterpriseRag.Application/
COPY src/EnterpriseRag.Domain/EnterpriseRag.Domain.csproj src/EnterpriseRag.Domain/
COPY src/EnterpriseRag.Infrastructure/EnterpriseRag.Infrastructure.csproj src/EnterpriseRag.Infrastructure/
COPY src/EnterpriseRag.Shared/EnterpriseRag.Shared.csproj src/EnterpriseRag.Shared/
RUN dotnet restore src/EnterpriseRag.API/EnterpriseRag.API.csproj
COPY src/ src/
RUN dotnet publish src/EnterpriseRag.API/EnterpriseRag.API.csproj \
      -c Release --no-restore -o /app/publish /p:UseAppHost=false \
 && rm -f /app/publish/appsettings.Development.json /app/publish/*.pdb

FROM ${RUNTIME_IMAGE} AS final
ARG VERSION=0.0.0-local
ARG REVISION=unknown
LABEL org.opencontainers.image.title="enterprise-rag-api" \
      org.opencontainers.image.description="Enterprise RAG ASP.NET Core API" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.source="https://github.com/reemtarek/enterprise-rag"
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_gcServer=0 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
COPY --from=build /app/publish .
# Mount point for the document store (Compose named volume `documents-data`). Created here owned by the app user, so
# Docker copies that ownership into a NEW empty named volume on first mount and uid 1654 can write to it.
RUN mkdir -p /var/lib/enterprise-rag/documents \
 && chown "$APP_UID:$APP_UID" /var/lib/enterprise-rag/documents \
 && chmod 0750 /var/lib/enterprise-rag/documents
# Non-root: the base image defines user "app" (uid/gid 1654, exported as $APP_UID).
USER $APP_UID
EXPOSE 8080
# No HEALTHCHECK here: the image has no curl/wget and adding one just for probing widens the attack surface.
# The Compose file defines the healthcheck (GET /health/live and /health/ready on :8080).
# Missing/invalid required config: the host logs the OptionsValidationException (stdout JSON + stderr) and the process
# exits 139 (observed with/without DOTNET_EnableDiagnostics=0 and --ulimit core=0; the managed message is always printed).
# Treat any non-zero exit as failure; do not rely on the exact code.
# Runs with --read-only --tmpfs /tmp (nothing is written outside /tmp).
ENTRYPOINT ["dotnet", "EnterpriseRag.API.dll"]
