FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY AsyncExportHub.slnx* AsyncExportHub.sln* ./
COPY src/ExportHub.Contracts/ExportHub.Contracts.csproj src/ExportHub.Contracts/
COPY src/ExportHub.Api/ExportHub.Api.csproj src/ExportHub.Api/
RUN dotnet restore src/ExportHub.Api/ExportHub.Api.csproj

COPY src/ExportHub.Contracts/ src/ExportHub.Contracts/
COPY src/ExportHub.Api/ src/ExportHub.Api/
RUN dotnet publish src/ExportHub.Api/ExportHub.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "ExportHub.Api.dll"]
