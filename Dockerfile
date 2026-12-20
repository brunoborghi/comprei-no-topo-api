# Multi-stage Dockerfile otimizado para .NET 10 Clean Architecture no Google Cloud Run
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copia solution e .csproj primeiro para aproveitar cache de layers do Docker
COPY CompreiNoTopo.sln ./
COPY src/CompreiNoTopo.Domain/CompreiNoTopo.Domain.csproj src/CompreiNoTopo.Domain/
COPY src/CompreiNoTopo.Application/CompreiNoTopo.Application.csproj src/CompreiNoTopo.Application/
COPY src/CompreiNoTopo.Infrastructure/CompreiNoTopo.Infrastructure.csproj src/CompreiNoTopo.Infrastructure/
COPY src/CompreiNoTopo.Api/CompreiNoTopo.Api.csproj src/CompreiNoTopo.Api/

RUN dotnet restore src/CompreiNoTopo.Api/CompreiNoTopo.Api.csproj

COPY src/ src/
RUN dotnet publish src/CompreiNoTopo.Api/CompreiNoTopo.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

# Runtime chiseled (distroless, menor tamanho e menor superfície de ataque)
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS final
WORKDIR /app
COPY --from=build /app/publish ./

ENV ASPNETCORE_ENVIRONMENT=Production
ENV PORT=8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "CompreiNoTopo.Api.dll"]
