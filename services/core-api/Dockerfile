FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/Mod04.IndexingApi/Mod04.IndexingApi.csproj src/Mod04.IndexingApi/
RUN dotnet restore src/Mod04.IndexingApi/Mod04.IndexingApi.csproj

COPY src/Mod04.IndexingApi/ src/Mod04.IndexingApi/
RUN dotnet publish src/Mod04.IndexingApi/Mod04.IndexingApi.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:5040 \
    TZ=Asia/Ho_Chi_Minh

RUN apt-get update && apt-get install -y --no-install-recommends curl tzdata fonts-liberation \
    && rm -rf /var/lib/apt/lists/* \
    && useradd -m -u 10004 mod04

COPY --from=build --chown=mod04:mod04 /app/publish ./

USER mod04
EXPOSE 5040

HEALTHCHECK --interval=15s --timeout=5s --start-period=20s --retries=3 \
    CMD curl -fsS http://localhost:5040/healthz || exit 1

ENTRYPOINT ["dotnet", "Mod04.IndexingApi.dll"]

