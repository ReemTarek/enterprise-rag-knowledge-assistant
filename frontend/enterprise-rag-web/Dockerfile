# syntax=docker/dockerfile:1
# Build context: frontend/enterprise-rag-web.   docker build -t enterprise-rag-web:local frontend/enterprise-rag-web
# Pinned base images (verified 2026-12-16): Node 24.22 (engines ^24.15), nginx-unprivileged 1.30 (non-root uid 101, port 8080).
ARG NODE_IMAGE=node:24.22-bookworm-slim
ARG NGINX_IMAGE=nginxinc/nginx-unprivileged:1.30-alpine

FROM ${NODE_IMAGE} AS build
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY . .
RUN npm run build
# Fails the image build if the output needs an inline script or a third-party origin (strict CSP: script-src 'self').
RUN npm run check:build-csp

FROM ${NGINX_IMAGE} AS final
ARG VERSION=0.0.0-local
ARG REVISION=unknown
LABEL org.opencontainers.image.title="enterprise-rag-web" \
      org.opencontainers.image.description="Enterprise RAG Angular client served by nginx, proxying /api and /health" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.source="https://github.com/reemtarek/enterprise-rag"
# API_UPSTREAM is substituted into the template at container start (official image entrypoint: envsubst on /etc/nginx/templates/*.template).
ENV API_UPSTREAM=http://api:8080
ENV NGINX_RESOLVER=127.0.0.11
COPY nginx/default.conf.template /etc/nginx/templates/default.conf.template
COPY nginx/security-headers.conf /etc/nginx/snippets/security-headers.conf
COPY --from=build /app/dist/enterprise-rag-web/browser /usr/share/nginx/html
USER 101
# Runs as uid 101 (nginx) and listens on 8080. With --read-only mount tmpfs on /tmp, /var/cache/nginx and /etc/nginx/conf.d
# (the entrypoint renders the template into conf.d at start).
EXPOSE 8080
