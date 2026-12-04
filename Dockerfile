# HostControl hub image. Also carries the agent binaries (linux-x64, linux-arm64) that the hub serves to hosts.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG VERSION=0.1.0
ARG REVISION=dev
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props hostcontrol.slnx ./
COPY src/HostControl.Protocol/HostControl.Protocol.csproj src/HostControl.Protocol/
COPY src/HostControl.Agent/HostControl.Agent.csproj src/HostControl.Agent/
COPY src/HostControl.Hub/HostControl.Hub.csproj src/HostControl.Hub/
RUN dotnet restore src/HostControl.Hub/HostControl.Hub.csproj -r linux-x64 -p:PublishReadyToRun=true

COPY src/ src/
# ReadyToRun: precompiled code instead of JIT at start. On a loaded host the hub needed over 20 s of CPU to start,
# and its first calls to the agents ran into their timeouts (the image is built for linux/amd64 only).
RUN dotnet publish src/HostControl.Hub -c Release --no-restore -r linux-x64 --self-contained false -p:PublishReadyToRun=true -o /out/hub \
      -p:UseAppHost=false -p:Version=$VERSION -p:InformationalVersion=$VERSION+$REVISION \
 && for rid in linux-x64 linux-arm64; do \
      dotnet publish src/HostControl.Agent -c Release -r $rid -o /out/agent/$rid \
        -p:Version=$VERSION -p:InformationalVersion=$VERSION+$REVISION || exit 1; \
      find /out/agent/$rid -type f ! -name hostcontrol-agent -delete; \
    done

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG VERSION=0.1.0
ARG REVISION=dev
LABEL org.opencontainers.image.title="hostcontrol" \
      org.opencontainers.image.description="Central management for docker compose projects and dockerweb stages" \
      org.opencontainers.image.source="https://github.com/cpfaffinger/hostcontrol" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version="$VERSION" \
      org.opencontainers.image.revision="$REVISION"
WORKDIR /app
COPY --from=build /out/hub ./
COPY --from=build /out/agent ./agent/
COPY --chmod=755 install/agent.sh ./install/agent.sh
COPY --chmod=755 docker/hostcontrol /usr/local/bin/hostcontrol
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Hub__DataPath=/data \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
USER app
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s CMD ["dotnet", "/app/HostControl.Hub.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "/app/HostControl.Hub.dll"]
