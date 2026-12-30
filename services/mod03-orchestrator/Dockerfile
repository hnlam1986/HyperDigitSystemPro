# MOD-03 Workflow & Queue Orchestrator — ASP.NET Core 10 (LAN Offline Ready)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/Mod03.Orchestrator/Mod03.Orchestrator.csproj src/Mod03.Orchestrator/
RUN dotnet restore src/Mod03.Orchestrator/Mod03.Orchestrator.csproj

COPY src/Mod03.Orchestrator/ src/Mod03.Orchestrator/
RUN dotnet publish src/Mod03.Orchestrator/Mod03.Orchestrator.csproj \
    -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:5030 \
    TZ=Asia/Ho_Chi_Minh

RUN apt-get update && apt-get install -y --no-install-recommends curl tzdata \
    && rm -rf /var/lib/apt/lists/* \
    && useradd -m -u 10001 mod03

COPY --from=build /app/publish ./
RUN chown -R mod03:mod03 /app

USER mod03
EXPOSE 5030

HEALTHCHECK --interval=15s --timeout=5s --start-period=15s --retries=3 \
    CMD curl -fsS http://127.0.0.1:5030/health || exit 1

ENTRYPOINT ["dotnet", "Mod03.Orchestrator.dll"]

