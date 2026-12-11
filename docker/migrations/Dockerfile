FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble AS build
ARG PublicSourceRevision
WORKDIR /src
RUN apt-get update --error-on=any \
 && DEBIAN_FRONTEND=noninteractive apt-get upgrade -y --no-install-recommends --with-new-pkgs \
 && rm -rf /var/lib/apt/lists/*
COPY . .
RUN dotnet publish src/NetRatel/NetRatel.Migrations/NetRatel.Migrations.csproj \
    --configuration Release --output /out /p:UseAppHost=false

RUN apt-get update && apt-get install -y --no-install-recommends python3
RUN python3 tools/ci/generate-runtime-sbom.py --project-assets src/NetRatel/NetRatel.Migrations/obj/project.assets.json --distribution /out --name NetRatel.Migrations --version "$(dotnet msbuild src/NetRatel/NetRatel.Migrations/NetRatel.Migrations.csproj -nologo -getProperty:Version)" --output /out/runtime.spdx.json

# The migrations executable requires Microsoft.NETCore.App, not the ASP.NET shared framework.
FROM mcr.microsoft.com/dotnet/runtime:10.0-noble AS final
ARG APP_USER=app
ARG APP_UID=2000
ARG APP_GID=2000
# Npgsql probes the platform GSSAPI provider while the migration service
# initializes its shared infrastructure. Keep the release migration image
# aligned with the API image's negotiated-authentication runtime dependency.
RUN apt-get update --error-on=any \
 && DEBIAN_FRONTEND=noninteractive apt-get upgrade -y --no-install-recommends --with-new-pkgs \
 && apt-get install -y --no-install-recommends libgssapi-krb5-2 \
 && rm -rf /var/lib/apt/lists/*
RUN set -eux; \
    if ! getent group "${APP_USER}" >/dev/null; then \
        groupadd -g "${APP_GID}" "${APP_USER}" || groupadd "${APP_USER}"; \
    fi; \
    if ! id -u "${APP_USER}" >/dev/null 2>&1; then \
        useradd -u "${APP_UID}" -g "${APP_USER}" -s /usr/sbin/nologin -m "${APP_USER}" || \
        useradd -g "${APP_USER}" -s /usr/sbin/nologin -m "${APP_USER}"; \
    fi; \
    mkdir -p /var/netratel; \
    chown -R "${APP_USER}:${APP_USER}" /var/netratel
WORKDIR /app
COPY --from=build /out .
COPY LICENSE NOTICE /app/licenses/
USER ${APP_USER}
ENTRYPOINT ["dotnet", "NetRatel.Migrations.dll"]
