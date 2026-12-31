FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json Directory.Build.props ./
COPY src/HeroesLobby.Contracts/ src/HeroesLobby.Contracts/
COPY src/HeroesLobby.NativeHost/ src/HeroesLobby.NativeHost/
COPY src/HeroesLobby.Server/ src/HeroesLobby.Server/
RUN dotnet publish src/HeroesLobby.Server -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

# Optional x86-64 Linux deployment. Only the runtime is built into the image.
# A private, patched game installation is mounted read-only when the container starts.
FROM debian:bookworm-slim AS wine-deps
RUN dpkg --add-architecture i386 && apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends wine wine32 xvfb xauth fonts-dejavu-core ca-certificates libicu72 libssl3 libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/*

FROM wine-deps AS merger
COPY --from=runtime /usr/share/dotnet /usr/share/dotnet
ENV PATH=/usr/share/dotnet:$PATH WINEDEBUG=-all WINEARCH=win32 WINEDLLOVERRIDES="version=n,b" \
    URLS=http://0.0.0.0:8080 Lobby__Database=/data/lobby.db Relay__CaptureDirectory=/data/relay-captures \
    Merger__Launcher=wine Merger__Server=http://127.0.0.1:8080 Merger__WarmWorkers=1 LANG=C.UTF-8
RUN useradd -m -u 1654 app && mkdir /data && chown app:app /data && install -d -m 1777 /tmp/.X11-unix
WORKDIR /app
COPY --from=build /app .
COPY deploy/merger.sh /app/merger.sh
RUN sed -i 's/\r$//' /app/merger.sh
USER app
EXPOSE 8080 5090
VOLUME /data
ENTRYPOINT ["sh", "/app/merger.sh"]

FROM runtime
WORKDIR /app
COPY --from=build /app .
ENV URLS=http://0.0.0.0:8080
ENV Lobby__Database=/data/lobby.db
ENV Relay__CaptureDirectory=/data/relay-captures
RUN mkdir /data && chown app:app /data
USER app
EXPOSE 8080 5090
VOLUME /data
ENTRYPOINT ["dotnet", "HeroesLobby.Server.dll"]
