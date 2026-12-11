# --- Base runtime image
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS base

# Retain the .NET base image's app UID/GID for rc.5 volume continuity.
ARG APP_USER=app
ARG APP_UID=1654
ARG APP_GID=1654
RUN test "$(id -u "${APP_USER}")" = "${APP_UID}" \
 && test "$(id -g "${APP_USER}")" = "${APP_GID}"

RUN apt-get update --error-on=any \
 && DEBIAN_FRONTEND=noninteractive apt-get upgrade -y --no-install-recommends --with-new-pkgs \
 && rm -rf /var/lib/apt/lists/*

# DataProtection keys dir. DEV mounts this path as the durable cookie key ring.
ENV NetRatel_KEYS_DIR=/var/netratel/keys \
    NetRatel_HTTP_PORT=9111 \
    ASPNETCORE_URLS=http://+:9111 \
    ASPNETCORE_HTTP_PORTS=9111

# Prepare writable locations and set ownership
RUN mkdir -p /app /var/netratel/keys \
 && chown -R ${APP_USER}:${APP_USER} /app /var/netratel

WORKDIR /app
EXPOSE 9111 9111
USER ${APP_USER}

# --- Build/Publish
FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble AS build
ARG PublicSourceRevision
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
RUN apt-get update --error-on=any \
 && DEBIAN_FRONTEND=noninteractive apt-get upgrade -y --no-install-recommends --with-new-pkgs \
 && rm -rf /var/lib/apt/lists/*
COPY ["global.json", "Directory.Build.props", "Directory.Build.targets", "./"]
COPY ["src/NetRatel/NetRatel.Web/NetRatel.Web.csproj", "src/NetRatel/NetRatel.Web/"]
COPY ["src/NetRatel/NetRatel.Application/NetRatel.Application.csproj", "src/NetRatel/NetRatel.Application/"]
COPY ["src/NetRatel/NetRatel.ServiceDefaults/NetRatel.ServiceDefaults.csproj", "src/NetRatel/NetRatel.ServiceDefaults/"]
COPY ["src/NetRatel/NetRatel.Shared/NetRatel.Shared.csproj", "src/NetRatel/NetRatel.Shared/"]
RUN dotnet restore "./src/NetRatel/NetRatel.Web/NetRatel.Web.csproj"
COPY . .
WORKDIR "/src/src/NetRatel/NetRatel.Web"
RUN dotnet build "./NetRatel.Web.csproj" -c "$BUILD_CONFIGURATION" -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./NetRatel.Web.csproj" -c "$BUILD_CONFIGURATION" -o /app/publish /p:UseAppHost=false
RUN apt-get update && apt-get install -y --no-install-recommends python3
RUN python3 /src/tools/ci/generate-runtime-sbom.py --project-assets obj/project.assets.json --distribution /app/publish --name NetRatel.Web --version "$(dotnet msbuild NetRatel.Web.csproj -nologo -getProperty:Version)" --output /app/publish/runtime.spdx.json
RUN python3 /src/tools/ci/verify-runtime-sbom.py --sbom /app/publish/runtime.spdx.json --root /app

# --- Final
FROM base AS final
WORKDIR /app
# If COPY --chown is not supported in your Docker, replace with plain COPY + RUN chown
COPY --chown=${APP_USER}:${APP_USER} --from=publish /app/publish .
COPY --chown=${APP_USER}:${APP_USER} docker/web/docker-entrypoint.sh /app/docker-entrypoint.sh
COPY --chown=${APP_USER}:${APP_USER} LICENSE NOTICE /app/licenses/
RUN chmod +x /app/docker-entrypoint.sh
ENTRYPOINT ["/app/docker-entrypoint.sh", "dotnet", "NetRatel.Web.dll"]
