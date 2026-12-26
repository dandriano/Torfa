# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:8.0-jammy AS build
WORKDIR /src

COPY src/Torfa/Torfa.csproj src/Torfa/
COPY src/Torfa.Api/Torfa.Api.csproj src/Torfa.Api/
COPY src/Torfa.Wasm/Torfa.Wasm.csproj src/Torfa.Wasm/
RUN dotnet restore src/Torfa.Api/Torfa.Api.csproj

COPY . .
RUN dotnet publish src/Torfa.Api/Torfa.Api.csproj -c Release --no-restore -o /app/publish \
    && mkdir -p /app/publish/data

RUN apt-get update \
    && apt-get install --no-install-recommends -y ffmpeg pax-utils \
    && ffmpeg -hide_banner -encoders 2>/dev/null | grep -q 'libvpx' \
    && ffmpeg -hide_banner -encoders 2>/dev/null | grep -q 'libopus' \
    && rm -rf /var/lib/apt/lists/*
    
COPY scripts/copy-ffmpeg-deps.sh /usr/local/bin/copy-ffmpeg-deps
RUN chmod +x /usr/local/bin/copy-ffmpeg-deps \
    && /usr/local/bin/copy-ffmpeg-deps /usr/bin/ffmpeg /ffmpeg-root

FROM mcr.microsoft.com/dotnet/aspnet:8.0-jammy-chiseled-extra AS runtime
ENV ASPNETCORE_HTTP_PORTS=8080
WORKDIR /app

COPY --from=build --chown=1654:1654 /app/publish/ ./
COPY --from=build /ffmpeg-root/ /

VOLUME ["/app/data"]
EXPOSE 8080
USER 1654
ENTRYPOINT ["dotnet", "Torfa.Api.dll"]
