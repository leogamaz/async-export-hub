FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY AsyncExportHub.slnx* AsyncExportHub.sln* ./
COPY src/ExportHub.Contracts/ExportHub.Contracts.csproj src/ExportHub.Contracts/
COPY src/ExportHub.Worker/ExportHub.Worker.csproj src/ExportHub.Worker/
RUN dotnet restore src/ExportHub.Worker/ExportHub.Worker.csproj

COPY src/ExportHub.Contracts/ src/ExportHub.Contracts/
COPY src/ExportHub.Worker/ src/ExportHub.Worker/
RUN dotnet publish src/ExportHub.Worker/ExportHub.Worker.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "ExportHub.Worker.dll"]
