# Build from the repository root (the server references aspire/DicomArchive.ServiceDefaults):
#   docker build -f server-dotnet/DicomArchive.Server/Dockerfile .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first so the package layer is cached until a project file changes
COPY aspire/DicomArchive.ServiceDefaults/DicomArchive.ServiceDefaults.csproj aspire/DicomArchive.ServiceDefaults/
COPY server-dotnet/DicomArchive.Server/DicomArchive.Server.csproj server-dotnet/DicomArchive.Server/
RUN dotnet restore server-dotnet/DicomArchive.Server/DicomArchive.Server.csproj

COPY aspire/DicomArchive.ServiceDefaults/ aspire/DicomArchive.ServiceDefaults/
COPY server-dotnet/DicomArchive.Server/ server-dotnet/DicomArchive.Server/
RUN dotnet publish server-dotnet/DicomArchive.Server/DicomArchive.Server.csproj \
        -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .

# Archive storage mount point, owned by the image's non-root user (uid/gid 1654)
RUN mkdir -p /data/received && chown app:app /data/received
USER app

ENV ASPNETCORE_HTTP_PORTS=8080 \
    STORAGE_BACKEND=local \
    LOCAL_STORAGE_PATH=/data/received
EXPOSE 8080

# Readiness: database reachable + storage writable (no curl in the base image)
HEALTHCHECK --interval=15s --timeout=5s --start-period=30s --retries=3 \
    CMD bash -c 'exec 3<>/dev/tcp/127.0.0.1/8080 && printf "GET /healthz HTTP/1.0\r\n\r\n" >&3 && grep -q "200 OK" <&3'

ENTRYPOINT ["dotnet", "DicomArchive.Server.dll"]
