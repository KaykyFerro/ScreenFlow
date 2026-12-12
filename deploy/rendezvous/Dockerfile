# Servidor de sinalização (rendezvous) do P2P da rede privada do ScreenFlow.
# Contexto de build: a raiz do repositório.  docker build -f deploy/rendezvous/Dockerfile -t screenflow-rendezvous .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
COPY Directory.Build.props ./
COPY src/ScreenFlow.Core/ src/ScreenFlow.Core/
COPY src/ScreenFlow.Rendezvous/ src/ScreenFlow.Rendezvous/
RUN dotnet publish src/ScreenFlow.Rendezvous/ScreenFlow.Rendezvous.csproj -c Release -o /out --nologo

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out ./
# Usuário sem privilégio que já vem na imagem do .NET. Porta 8080 só HTTP: o TLS fica no Caddy.
USER $APP_UID
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=0
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 CMD ["dotnet", "screenflow-rendezvous.dll", "--health"]
ENTRYPOINT ["dotnet", "screenflow-rendezvous.dll"]
