# Image of a host that uses Portaqor, here samples/Sample.Host. Build it from the root of the repository:
#   docker build -f deploy/Dockerfile -t portaqor-host .
# Without internet, restore from a folder that has the packages of the lock files, such as the NuGet cache of a machine that has built the solution:
#   docker build -f deploy/Dockerfile --build-context packages=$HOME/.nuget/packages -t portaqor-host .
# It builds with the SDK image and runs on the ASP.NET image. It has no certificate, key or setting of its own.
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:11.0
ARG NODE_IMAGE=node:24-alpine

# The browser client that the pages of the sample load, for compose.yml: docker build --target client.
FROM ${NODE_IMAGE} AS client
WORKDIR /client
COPY src/client/package.json src/client/package-lock.json ./
RUN npm ci --ignore-scripts --no-audit --no-fund
COPY src/client .
RUN npm run build

# The build context "packages" takes the place of this empty stage.
FROM scratch AS packages

FROM ${SDK_IMAGE} AS build
# The host of your own: its project file, and the folders that it needs in Dockerfile.dockerignore.
ARG PROJECT=samples/Sample.Host/Sample.Host.csproj
WORKDIR /source
COPY . .
RUN --mount=type=bind,from=packages,target=/packages <<'RUN'
set -eu
# Vulnerabilities are checked by the release checks; a folder has no list of them.
if [ -n "$(find /packages -name '*.nupkg' -print -quit)" ]; then set -- --source /packages -p:NuGetAudit=false; else set --; fi
dotnet restore "$PROJECT" --locked-mode "$@"
# The licences and notices of every package in the image go into /app/licenses, see deploy/notices.targets.
dotnet publish "$PROJECT" -c Release --no-restore -p:UseAppHost=true -p:CustomAfterMicrosoftCommonTargets=/source/deploy/notices.targets -o /app
# One name for every host, for the entry point. Not a script, which would drop variables such as Portaqor__Callers__dataverse-second__Method,
# and not a link, which "docker cp" cannot bring to Windows. The program knows the name of its library, whatever its own is.
mv "/app/$(basename "$PROJECT" .csproj)" /app/host
RUN

FROM ${RUNTIME_IMAGE}
WORKDIR /app
COPY --from=build /app .
# The runtime writes its diagnostics pipes to /tmp, which a read-only file system does not have. The image has tzdata and ICU.
ENV DOTNET_EnableDiagnostics=0
# The user "app" of the .NET images, by number, so that orchestrators can see that it is not root.
USER 1654
EXPOSE 8080
# The image has no curl. Bash asks the host itself. Set HEALTH_PORT when the host listens where ASPNETCORE_HTTP_PORTS does not say.
HEALTHCHECK --interval=10s --timeout=10s --retries=6 --start-period=90s --start-interval=1s \
  CMD ["bash", "-c", "port=${HEALTH_PORT:-${ASPNETCORE_HTTP_PORTS%%;*}}; exec 3<>/dev/tcp/127.0.0.1/${port:-8080} && printf 'GET /health/started HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && read -r _ status _ <&3 && [ \"$status\" = 200 ]"]
ENTRYPOINT ["/app/host"]
