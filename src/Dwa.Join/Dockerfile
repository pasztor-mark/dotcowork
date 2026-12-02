FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
RUN apt-get update && apt-get install -y --no-install-recommends clang zlib1g-dev && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/Dwa.Protocol/Dwa.Protocol.csproj src/Dwa.Protocol/
COPY src/Dwa.Join/Dwa.Join.csproj src/Dwa.Join/
RUN arch=$([ "$TARGETARCH" = "arm64" ] && echo arm64 || echo x64) && dotnet restore src/Dwa.Join/Dwa.Join.csproj -r linux-$arch
COPY src/Dwa.Protocol/ src/Dwa.Protocol/
COPY src/Dwa.Join/ src/Dwa.Join/
RUN arch=$([ "$TARGETARCH" = "arm64" ] && echo arm64 || echo x64) && dotnet publish src/Dwa.Join/Dwa.Join.csproj -c Release -r linux-$arch --no-restore -o /app

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled
WORKDIR /app
COPY --from=build /app/dwa-join /app/dwa-join
USER 1654
EXPOSE 8081
ENTRYPOINT ["/app/dwa-join"]
