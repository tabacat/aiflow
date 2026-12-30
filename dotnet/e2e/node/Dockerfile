# A headless takt node and a stub project: the .NET build of dotnet/src/Aiflow of the working tree, as the installed
# app: the binary on PATH.
# Build context: the repository root (Dockerfile.dockerignore next to this file lets in only the build inputs of the app and
# the entrypoint). The image has git and openssl: the certs service runs it too, and make-certs.sh needs openssl.

# The page of the panel (panel/). Its files are the same for every platform.
FROM --platform=$BUILDPLATFORM node:24-slim AS panel
WORKDIR /panel
COPY panel/package.json panel/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY panel/ ./
RUN npm run build

# The executable as the publish job builds it: self-contained single file for the platform of the image. Without
# ReadyToRun: it only makes the start faster, and its compilation takes longer than the test wins.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS dotnet-build
ARG TARGETARCH
WORKDIR /src/dotnet
COPY dotnet/global.json dotnet/Directory.Build.props dotnet/Directory.Packages.props ./
COPY dotnet/src/ src/
COPY dotnet/app-plugins/Contracts.props app-plugins/
COPY dotnet/app-plugins/CliOpencode/ app-plugins/CliOpencode/
COPY plugins/takt/agents/ /src/plugins/takt/agents/
COPY plugins/takt/skills/ /src/plugins/takt/skills/
COPY plugins/takt/cli/ /src/plugins/takt/cli/
COPY --from=panel /panel/dist/ /panel-dist/
RUN case "${TARGETARCH:-amd64}" in arm64) rid=linux-arm64 ;; *) rid=linux-x64 ;; esac \
    && dotnet publish src/Aiflow/Aiflow.csproj -c Release -r "$rid" -p:PublishReadyToRun=false -p:PanelDist=/panel-dist -o /out \
    && dotnet publish app-plugins/CliOpencode/CliOpencode.csproj -c Release -o /out-cli-opencode

FROM debian:bookworm-slim
RUN apt-get update \
    && apt-get install -y --no-install-recommends git openssl ca-certificates jq \
    && rm -rf /var/lib/apt/lists/*

# The installed app: the single-file binary on PATH, as install.sh puts it, plus the built CliOpencode plugin
# so the e2e node recognizes the `opencode-0000e2e0` session (no opencode CLI binary is installed in the image).
COPY --from=dotnet-build /out/takt /usr/local/bin/takt
COPY --from=dotnet-build /out-cli-opencode /tmp/cli-opencode
RUN chmod 755 /usr/local/bin/takt

ENV TAKT_LANG=en

# The stub project: a git repository with one commit, no remote, set up by the plugin's own init.
# tick_seconds is the shortest the service allows, so the test sees queue passes quickly. It is a setting of the
# service: it goes into the service file ~/.takt/config.json, not into the project.
WORKDIR /work/webshop
RUN git config --global user.name "takt e2e" \
    && git config --global user.email "e2e@example.invalid" \
    && git config --global init.defaultBranch main \
    && git init -q . \
    && printf '# webshop\n' > README.md \
    && git add README.md \
    && git commit -qm "Initial commit" \
    && takt init \
    && mkdir -p "$HOME/.takt" \
    && if [ -f "$HOME/.takt/config.json" ]; then cfg="$HOME/.takt/config.json"; else echo '{}' > /tmp/empty.json; cfg=/tmp/empty.json; fi \
    && jq '.tick_seconds = 10' "$cfg" > /tmp/config.json \
    && mv /tmp/config.json "$HOME/.takt/config.json" \
    && ver="$(jq -r .version /tmp/cli-opencode/plugin.json)" \
    && mkdir -p "$HOME/.takt/app-plugins/cli-opencode/versions/$ver" \
    && cp -a /tmp/cli-opencode/. "$HOME/.takt/app-plugins/cli-opencode/versions/$ver/" \
    && rm -rf /tmp/cli-opencode \
    && jq -n --arg v "$ver" '{"plugins":{"cli-opencode":{"folder":$v,"version":$v,"entry":"CliOpencode.dll","enabled":true,"rights":["cli"]}}}' > "$HOME/.takt/app-plugins/plugins.json" \
    && git add -A \
    && git commit -qm "takt init"

COPY dotnet/e2e/node/entrypoint.sh /usr/local/bin/entrypoint.sh
ENTRYPOINT ["sh", "/usr/local/bin/entrypoint.sh"]
