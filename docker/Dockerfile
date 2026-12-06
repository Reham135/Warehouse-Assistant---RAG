FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props WarehouseAssistant.sln ./
COPY src/ src/
COPY tests/ tests/
RUN dotnet publish src/WarehouseAssistant.Api -c Release -o /out/api \
 && dotnet publish src/WarehouseAssistant.DbSetup -c Release -o /out/dbsetup

# One-shot job that creates and seeds the demo database (used by docker-compose.sql.yml).
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS dbsetup
WORKDIR /app
COPY --from=build /out/dbsetup .
ENTRYPOINT ["dotnet", "WarehouseAssistant.DbSetup.dll"]

# Keep the API as the LAST stage: it is what `docker build` produces when no target is named.
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS api
WORKDIR /app
COPY --from=build /out/api .
ENTRYPOINT ["dotnet", "WarehouseAssistant.Api.dll"]
