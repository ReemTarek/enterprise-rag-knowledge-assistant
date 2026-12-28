# syntax=docker/dockerfile:1
# Build context: repository root.   docker build -f src/EnterpriseRag.Worker/Dockerfile -t enterprise-rag-worker:local .
# Pinned base images: see the API Dockerfile. The Worker needs the aspnet image, not runtime: Serilog.AspNetCore pulls in the
# Microsoft.AspNetCore.App framework (verified: on runtime:11.0 it exits 150 "framework not found").
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0.101
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:11.0.1

FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/EnterpriseRag.Worker/EnterpriseRag.Worker.csproj src/EnterpriseRag.Worker/
COPY src/EnterpriseRag.Application/EnterpriseRag.Application.csproj src/EnterpriseRag.Application/
COPY src/EnterpriseRag.Domain/EnterpriseRag.Domain.csproj src/EnterpriseRag.Domain/
COPY src/EnterpriseRag.Infrastructure/EnterpriseRag.Infrastructure.csproj src/EnterpriseRag.Infrastructure/
COPY src/EnterpriseRag.Shared/EnterpriseRag.Shared.csproj src/EnterpriseRag.Shared/
RUN dotnet restore src/EnterpriseRag.Worker/EnterpriseRag.Worker.csproj
COPY src/ src/
RUN dotnet publish src/EnterpriseRag.Worker/EnterpriseRag.Worker.csproj \
      -c Release --no-restore -o /app/publish /p:UseAppHost=false \
 && rm -f /app/publish/appsettings.Development.json /app/publish/*.pdb

FROM ${RUNTIME_IMAGE} AS final
ARG VERSION=0.0.0-local
ARG REVISION=unknown
LABEL org.opencontainers.image.title="enterprise-rag-worker" \
      org.opencontainers.image.description="Enterprise RAG background worker" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.source="https://github.com/reemtarek/enterprise-rag"
WORKDIR /app
ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_ENVIRONMENT=Production \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_gcServer=0 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
COPY --from=build /app/publish .
# Document store mount point owned by the app user (see the API Dockerfile; both images use uid 1654).
RUN mkdir -p /var/lib/enterprise-rag/documents \
 && chown "$APP_UID:$APP_UID" /var/lib/enterprise-rag/documents \
 && chmod 0750 /var/lib/enterprise-rag/documents
USER $APP_UID
# No port: the worker exposes no endpoint. Compose adds a heartbeat-file healthcheck (the indexing loop touches /tmp/worker-heartbeat) and the restart policy.
ENTRYPOINT ["dotnet", "EnterpriseRag.Worker.dll"]
