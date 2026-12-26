# Build the Drishti Remote relay/rendezvous server.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY global.json Directory.Build.props ./
COPY src/DrishtiRemote.Core/DrishtiRemote.Core.csproj src/DrishtiRemote.Core/
COPY src/DrishtiRemote.Server/DrishtiRemote.Server.csproj src/DrishtiRemote.Server/
RUN dotnet restore src/DrishtiRemote.Server/DrishtiRemote.Server.csproj

COPY assets/branding/ assets/branding/
COPY src/DrishtiRemote.Core/ src/DrishtiRemote.Core/
COPY src/DrishtiRemote.Server/ src/DrishtiRemote.Server/
RUN dotnet publish src/DrishtiRemote.Server/DrishtiRemote.Server.csproj \
    -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://0.0.0.0:47800 \
    DRISHTI_URLS=http://0.0.0.0:47800 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

EXPOSE 47800 47800/udp
COPY --from=build /app/publish .
USER $APP_UID

ENTRYPOINT ["dotnet", "DrishtiRemote.Server.dll"]
