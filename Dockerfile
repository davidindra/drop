# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Drop/Drop.csproj src/Drop/
# Publish for linux-x64 only: else the native libraries (SQLite, SkiaSharp) of all platforms
# make the image approximately 30 times larger.
RUN dotnet restore src/Drop/Drop.csproj -r linux-x64
COPY src/Drop/ src/Drop/
# The application embeds the drop command (GET /cli/drop).
COPY tools/drop tools/drop
# The image has no .git directory: CI gives the commit for the version shown in the footer.
ARG SOURCE_REVISION=""
RUN dotnet publish src/Drop/Drop.csproj -c Release -r linux-x64 --self-contained false -o /app --no-restore /p:UseAppHost=false \
    /p:SourceRevisionId=${SOURCE_REVISION} \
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
