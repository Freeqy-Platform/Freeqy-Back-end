# Build context is the repository root (see compose.yaml):
#   docker build -f src/Freeqy.Api/Dockerfile .
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app
EXPOSE 8080

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /repo

# Restore first so the layer is cached until a project file changes
COPY src/Directory.Build.props src/Directory.Packages.props src/
COPY src/Freeqy.Domain/Freeqy.Domain.csproj src/Freeqy.Domain/
COPY src/Freeqy.Application/Freeqy.Application.csproj src/Freeqy.Application/
COPY src/Freeqy.Infrastructure/Freeqy.Infrastructure.csproj src/Freeqy.Infrastructure/
COPY src/Freeqy.Api/Freeqy.Api.csproj src/Freeqy.Api/
RUN dotnet restore src/Freeqy.Api/Freeqy.Api.csproj

COPY src/ src/
RUN dotnet publish src/Freeqy.Api/Freeqy.Api.csproj -c $BUILD_CONFIGURATION -o /app/publish --no-restore /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Freeqy.Api.dll"]
