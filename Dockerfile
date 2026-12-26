# Multi-stage Dockerfile otimizado para .NET 10 Clean Architecture no Google Cloud Run
FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /src

# Copia solution e .csproj primeiro para aproveitar cache de layers do Docker
COPY CompreiNoTopo.sln global.json ./
COPY src/CompreiNoTopo.Domain/CompreiNoTopo.Domain.csproj src/CompreiNoTopo.Domain/
COPY src/CompreiNoTopo.Application/CompreiNoTopo.Application.csproj src/CompreiNoTopo.Application/
COPY src/CompreiNoTopo.Infrastructure/CompreiNoTopo.Infrastructure.csproj src/CompreiNoTopo.Infrastructure/
COPY src/CompreiNoTopo.Api/CompreiNoTopo.Api.csproj src/CompreiNoTopo.Api/

RUN dotnet restore src/CompreiNoTopo.Api/CompreiNoTopo.Api.csproj

COPY src/ src/
RUN dotnet publish src/CompreiNoTopo.Api/CompreiNoTopo.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

# A carteira usa tzdata (America/Sao_Paulo) e ICU (pt-BR).
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled-extra AS final
WORKDIR /app
COPY --from=build /app/publish ./

ENV ASPNETCORE_ENVIRONMENT=Production
ENV PORT=8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "CompreiNoTopo.Api.dll"]
