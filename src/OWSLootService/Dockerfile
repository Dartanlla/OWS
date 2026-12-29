FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY OWSLootService/OWSLootService.csproj OWSLootService/
RUN dotnet restore OWSLootService/OWSLootService.csproj
COPY OWSLootService/ OWSLootService/
RUN dotnet publish OWSLootService/OWSLootService.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "OWSLootService.dll"]
