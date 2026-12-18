# syntax=docker/dockerfile:1
# Build context: repository root.   docker build -f deploy/migrate/Dockerfile -t enterprise-rag-migrate:local .
# One-shot image that applies EF Core migrations using a self-contained EF bundle.
# Usage: docker run --rm -e Database__ConnectionString="Server=...;..." enterprise-rag-migrate:local
#   (the design-time factory reads Database__ConnectionString; `--connection "<cs>"` as an argument also works)
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0.101
ARG RUNTIME_DEPS_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0.1

FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY .config/dotnet-tools.json .config/
COPY src/EnterpriseRag.Infrastructure/EnterpriseRag.Infrastructure.csproj src/EnterpriseRag.Infrastructure/
COPY src/EnterpriseRag.Application/EnterpriseRag.Application.csproj src/EnterpriseRag.Application/
COPY src/EnterpriseRag.Domain/EnterpriseRag.Domain.csproj src/EnterpriseRag.Domain/
COPY src/EnterpriseRag.Shared/EnterpriseRag.Shared.csproj src/EnterpriseRag.Shared/
RUN dotnet tool restore \
 && dotnet restore src/EnterpriseRag.Infrastructure/EnterpriseRag.Infrastructure.csproj -r linux-x64
COPY src/ src/
RUN dotnet ef migrations bundle --self-contained -r linux-x64 \
      --project src/EnterpriseRag.Infrastructure --startup-project src/EnterpriseRag.Infrastructure \
      -o /out/efbundle --force

# runtime-deps is enough: the bundle is self-contained (ICU/OpenSSL deps come from this image).
FROM ${RUNTIME_DEPS_IMAGE} AS final
ARG VERSION=0.0.0-local
ARG REVISION=unknown
LABEL org.opencontainers.image.title="enterprise-rag-migrate" \
      org.opencontainers.image.description="Applies Enterprise RAG EF Core migrations (idempotent)" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.source="https://github.com/reemtarek/enterprise-rag"
WORKDIR /app
ENV DOTNET_EnableDiagnostics=0 DOTNET_CLI_TELEMETRY_OPTOUT=1
COPY --from=build /out/efbundle /app/efbundle
USER $APP_UID
ENTRYPOINT ["/app/efbundle"]
