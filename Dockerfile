FROM node:24-bookworm-slim AS web
WORKDIR /build/client
COPY client/package.json client/package-lock.json ./
RUN npm ci
COPY client/ ./
RUN npm run build

# Release CI supplies a named web-dist context. Local builds use this stage.
FROM scratch AS web-dist
COPY --from=web /build/client/dist/ /

# Empty defaults for local builds. CI supplies both named contexts.
FROM scratch AS verifier-stage
FROM scratch AS verifier-source
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS publish
COPY --from=verifier-stage / /verifier/
ARG REQUIRE_VERIFIER=0
WORKDIR /build
COPY src/MangaOrganizer.Server/MangaOrganizer.Server.csproj src/MangaOrganizer.Server/packages.lock.json src/MangaOrganizer.Server/
RUN dotnet restore src/MangaOrganizer.Server --locked-mode
COPY src/MangaOrganizer.Server/ src/MangaOrganizer.Server/
COPY LICENSE THIRD-PARTY-NOTICES.txt ./
COPY --from=web-dist / client/dist/
ARG VERSION=1.0.0
ARG TARGETARCH
RUN case "${TARGETARCH:-$(dpkg --print-architecture)}" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) exit 1 ;; \
    esac && verifier="" && \
    if [ "$REQUIRE_VERIFIER" = 1 ]; then \
      test -s /verifier/files.sha256 || exit 1; \
      verifier=-p:PrivateApkVerifierDir=/verifier; \
    fi && dotnet publish src/MangaOrganizer.Server --no-restore --no-self-contained -r "$rid" -c Release -p:Version="$VERSION" -o /publish $verifier
COPY --from=verifier-source / /publish/verifier-source/
RUN if [ "$REQUIRE_VERIFIER" = 1 ]; then test -x /publish/apk-verifier/runtime/bin/java && test -s /publish/apk-verifier/isolate.so && test -s /publish/verifier-source/Yomifold-verifier-sources.zip; fi

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS= \
    ASPNETCORE_URLS=http://0.0.0.0:8787 \
    MANGA_ORGANIZER_DATA_DIR=/config
RUN mkdir -p /config && chown app:app /config
COPY --from=publish /publish .
USER app
EXPOSE 8787
ENTRYPOINT ["dotnet", "MangaOrganizer.Server.dll"]
