# ── MyHub API (per-tenant instance): 2D transcode + Stripe consumer + IdP ──────
# Stage 1: build/publish
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish MyHub.VideoHosting.API/MyHub.VideoHosting.API.csproj \
    -c Release -o /app/publish

# Stage 2: runtime (+ static ffmpeg/ffprobe for the HLS transcode pipeline)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

COPY --from=mwader/static-ffmpeg:latest /ffmpeg /usr/local/bin/ffmpeg
COPY --from=mwader/static-ffmpeg:latest /ffprobe /usr/local/bin/ffprobe

# This also carries .changes/*.md (the MyHub-news release notes the startup seeder reads): they are
# linked into the publish output by a Content item in the API csproj rather than COPY'd separately here,
# so the same files are present under `dotnet run` and in the test hosts too.
COPY --from=build /app/publish .

# Non-root user + writable temp dir for ffmpeg transcode jobs (ProcessingTempDir), and the Data
# Protection keys dir (/keys, compose volume). /keys must be appuser-owned in the image so a FRESH
# named volume inherits that ownership on first mount — otherwise it defaults to root:root and the
# non-root app can't write keys (CryptographicException on every antiforgery/cookie op -> login 500).
RUN groupadd --gid 1001 appgroup \
 && useradd --uid 1001 --gid 1001 --no-create-home --no-user-group appuser \
 && chown -R appuser:appgroup /app \
 && mkdir -p /tmp/myhub-processing && chown appuser:appgroup /tmp/myhub-processing \
 && mkdir -p /keys && chown appuser:appgroup /keys

USER appuser

# Commit SHA baked in at build (passed by CI) for the /version deploy-verification endpoint.
ARG COMMIT_SHA=unknown
ENV COMMIT_SHA=${COMMIT_SHA}
ENV ASPNETCORE_URLS=http://+:8080
ENV ProcessingTempDir=/tmp/myhub-processing
EXPOSE 8080

ENTRYPOINT ["dotnet", "MyHub.VideoHosting.API.dll"]
