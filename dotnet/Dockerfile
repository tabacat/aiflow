# Build context: the repository root (`docker build -f dotnet/Dockerfile .`). The app embeds texts of the plugin from
# the same commit (agents/, skills/, cli/); Dockerfile.dockerignore lets in only the build inputs.

# The page of the panel (panel/). Its files are the same for every platform.
FROM --platform=$BUILDPLATFORM node:24-slim AS panel
WORKDIR /panel
COPY panel/package.json panel/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY panel/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src/dotnet

COPY dotnet/global.json dotnet/Directory.Build.props dotnet/Directory.Packages.props ./
COPY dotnet/src/Aiflow/Aiflow.csproj src/Aiflow/
COPY dotnet/src/Aiflow.Core/Aiflow.Core.csproj src/Aiflow.Core/
COPY dotnet/src/Aiflow.Tools/Aiflow.Tools.csproj src/Aiflow.Tools/
COPY dotnet/src/Aiflow.Queue/Aiflow.Queue.csproj src/Aiflow.Queue/
COPY dotnet/src/Aiflow.View/Aiflow.View.csproj src/Aiflow.View/
COPY dotnet/src/Aiflow.Web/Aiflow.Web.csproj dotnet/src/Aiflow.Web/Panel.targets src/Aiflow.Web/
COPY dotnet/src/Aiflow.Service/Aiflow.Service.csproj src/Aiflow.Service/
COPY dotnet/src/Aiflow.Plugin/Aiflow.Plugin.csproj dotnet/src/Aiflow.Plugin/Contract.props src/Aiflow.Plugin/
COPY dotnet/src/Aiflow.Plugin.Secrets/Aiflow.Plugin.Secrets.csproj src/Aiflow.Plugin.Secrets/
COPY dotnet/src/Aiflow.Plugin.Projects/Aiflow.Plugin.Projects.csproj src/Aiflow.Plugin.Projects/
COPY dotnet/src/Aiflow.Plugin.Tasks/Aiflow.Plugin.Tasks.csproj src/Aiflow.Plugin.Tasks/
COPY dotnet/src/Aiflow.Plugin.Tasks.Create/Aiflow.Plugin.Tasks.Create.csproj src/Aiflow.Plugin.Tasks.Create/
COPY dotnet/src/Aiflow.Plugin.Events/Aiflow.Plugin.Events.csproj src/Aiflow.Plugin.Events/
COPY dotnet/src/Aiflow.Plugin.Notifications/Aiflow.Plugin.Notifications.csproj src/Aiflow.Plugin.Notifications/
COPY dotnet/src/Aiflow.Plugin.Tab/Aiflow.Plugin.Tab.csproj src/Aiflow.Plugin.Tab/
COPY dotnet/src/Aiflow.Plugin.Plans.Approve/Aiflow.Plugin.Plans.Approve.csproj src/Aiflow.Plugin.Plans.Approve/
COPY dotnet/src/Aiflow.Plugin.Paths.Allow/Aiflow.Plugin.Paths.Allow.csproj src/Aiflow.Plugin.Paths.Allow/
COPY dotnet/src/Aiflow.Plugin.Merge/Aiflow.Plugin.Merge.csproj src/Aiflow.Plugin.Merge/
COPY dotnet/src/Aiflow.Plugin.Settings.Security/Aiflow.Plugin.Settings.Security.csproj src/Aiflow.Plugin.Settings.Security/
COPY dotnet/src/Aiflow.Plugin.Agents.Tools/Aiflow.Plugin.Agents.Tools.csproj src/Aiflow.Plugin.Agents.Tools/
COPY dotnet/src/Aiflow.Plugin.Agents/Aiflow.Plugin.Agents.csproj src/Aiflow.Plugin.Agents/
COPY dotnet/src/Aiflow.Plugin.Agents.Shared/Aiflow.Plugin.Agents.Shared.csproj src/Aiflow.Plugin.Agents.Shared/
COPY dotnet/src/Aiflow.Plugin.Cli/Aiflow.Plugin.Cli.csproj src/Aiflow.Plugin.Cli/
COPY dotnet/src/Aiflow.PluginHost/Aiflow.PluginHost.csproj src/Aiflow.PluginHost/
RUN dotnet restore src/Aiflow/Aiflow.csproj

COPY dotnet/src/ src/
COPY plugins/aiflow/agents/ /src/plugins/aiflow/agents/
COPY plugins/aiflow/skills/ /src/plugins/aiflow/skills/
COPY plugins/aiflow/cli/ /src/plugins/aiflow/cli/
COPY --from=panel /panel/dist/ /panel-dist/
# No runtime identifier: the image gets the framework-dependent build, the runtime is in the base image.
RUN dotnet publish src/Aiflow/Aiflow.csproj -c Release --no-restore -p:PanelDist=/panel-dist -o /app

# The chiseled image has no shell: create /data here and copy it with the app user (UID 1654) as the owner,
# so a fresh named volume mounted on /data is writable.
RUN mkdir -p /data/keys

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime

# OCI metadata for local builds. The hub-image workflow sets the same keys and adds version, revision and created.
LABEL org.opencontainers.image.title="aiflow" \
      org.opencontainers.image.description="Server for aiflow nodes: node authentication, state snapshots, remote commands and the web panel (ASP.NET Core, SQLite)" \
      org.opencontainers.image.source="https://github.com/tabacat/claude-plugins" \
      org.opencontainers.image.url="https://github.com/tabacat/claude-plugins" \
      org.opencontainers.image.documentation="https://github.com/tabacat/claude-plugins/blob/master/dotnet/README.md" \
      org.opencontainers.image.vendor="tabacat"

WORKDIR /app
COPY --from=build /app .
COPY --from=build --chown=1654:1654 /data /data

ENV ASPNETCORE_URLS=http://+:8080 \
    Aiflow__DataDir=/data

USER 1654
EXPOSE 8080
VOLUME /data
ENTRYPOINT ["dotnet", "aiflow.dll", "up", "--foreground", "--hub"]
