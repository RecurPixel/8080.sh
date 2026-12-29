# syntax=docker/dockerfile:1

# --- Build stage (Debian/glibc SDK — zero Node.js) ---
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
ARG TAILWIND_VERSION=v4.1.18
ARG APP_VERSION=dev
WORKDIR /src

# Download pinned Debian/glibc Tailwind v4 standalone CLI (never musl)
RUN case "${TARGETARCH}" in \
      amd64) TW_ASSET="tailwindcss-linux-x64" ;; \
      arm64) TW_ASSET="tailwindcss-linux-arm64" ;; \
      *) echo "Unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
    esac \
    && curl -fsSL -o /usr/local/bin/tailwindcss "https://github.com/tailwindlabs/tailwindcss/releases/download/${TAILWIND_VERSION}/${TW_ASSET}" \
    && chmod +x /usr/local/bin/tailwindcss

# Copy build & project metadata first for layer caching
COPY Directory.Build.props Eighty80.sln ./
COPY src/Eighty80.Domain/Eighty80.Domain.csproj src/Eighty80.Domain/
COPY src/Eighty80.Application/Eighty80.Application.csproj src/Eighty80.Application/
COPY src/Eighty80.Infrastructure/Eighty80.Infrastructure.csproj src/Eighty80.Infrastructure/
COPY src/Eighty80.Web/Eighty80.Web.csproj src/Eighty80.Web/

RUN dotnet restore src/Eighty80.Web/Eighty80.Web.csproj

# Copy source and compile minified Tailwind v4 CSS
COPY src/ src/
RUN /usr/local/bin/tailwindcss \
      -i src/Eighty80.Web/Styles/app.css \
      -o src/Eighty80.Web/wwwroot/css/app.css \
      --minify \
    && dotnet publish src/Eighty80.Web/Eighty80.Web.csproj -c Release -o /app/publish --no-restore -p:InformationalVersion="${APP_VERSION}"

# --- Runtime stage (non-root UID 1654 / APP_UID) ---
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
LABEL org.opencontainers.image.source="https://github.com/RecurPixel/8080.sh" \
      org.opencontainers.image.description="Plain-English webhook filter and reliable notification router on .NET 10 and PostgreSQL 17" \
      org.opencontainers.image.licenses="FSL-1.1-Apache-2.0"
WORKDIR /app

RUN mkdir -p /app/keys && chown -R 1654:1654 /app

COPY --from=build --chown=1654:1654 /app/publish .

USER $APP_UID

# .NET 10 GC tuning:
# CRITICAL: DOTNET_GCHeapHardLimit and DOTNET_GCHeapHardLimitPercent are ALWAYS parsed as HEXADECIMAL.
# 0xC800000 = 200 MiB (209,715,200 bytes).
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=0 \
    DOTNET_GCConserveMemory=5 \
    DOTNET_GCHeapHardLimit=0xC800000

EXPOSE 8080

ENTRYPOINT ["dotnet", "Eighty80.Web.dll"]
