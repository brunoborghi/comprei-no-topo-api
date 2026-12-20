# Multi-stage Dockerfile otimizado para .NET 10 no Google Cloud Run
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY CompreiNoTopo.Api.csproj ./
RUN dotnet restore CompreiNoTopo.Api.csproj

COPY . ./
RUN dotnet publish CompreiNoTopo.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

# Runtime chiseled (distroless, menor tamanho e menor superfície de ataque)
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS final
WORKDIR /app
COPY --from=build /app/publish ./

ENV ASPNETCORE_ENVIRONMENT=Production
ENV PORT=8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "CompreiNoTopo.Api.dll"]
