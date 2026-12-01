# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Drop/Drop.csproj src/Drop/
RUN dotnet restore src/Drop/Drop.csproj
COPY src/Drop/ src/Drop/
RUN dotnet publish src/Drop/Drop.csproj -c Release -o /app --no-restore /p:UseAppHost=false \
 && mkdir -p /data-empty

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled
WORKDIR /app
COPY --from=build /app .
# Make an empty /data directory that the application user owns.
# The chiseled image has no shell, thus mkdir and chown are not possible in it.
COPY --from=build --chown=1654:1654 /data-empty /data
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DROP_DATA=/data
VOLUME /data
EXPOSE 8080
USER 1654
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s CMD ["dotnet", "Drop.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "Drop.dll"]
