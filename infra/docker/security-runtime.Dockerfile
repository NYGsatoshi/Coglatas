FROM mcr.microsoft.com/dotnet/sdk:11.0.100@sha256:65f3c7c6a25a239ab3e6719f2896147e7b68242ff2d8818dd70498bde6ef8bea

WORKDIR /src
ENV HOME=/home/app \
    DOTNET_CLI_HOME=/home/app \
    NUGET_PACKAGES=/opt/nuget/packages

COPY . .

RUN mkdir -p src/Coglatas.Web/wwwroot \
    && install -d -o app -g app /app/storage/uploads /app/data/protection-keys \
    && dotnet tool restore \
    && dotnet restore src/Coglatas.Web/Coglatas.Web.csproj /p:RestoreFallbackFolders= \
    && dotnet build src/Coglatas.Web/Coglatas.Web.csproj \
      --configuration Release \
      --no-restore \
      --disable-build-servers \
      -m:1

# EF copies its design-time build host beside both project outputs on first use.
# Prepare those files during the build so the runtime can keep bin read-only.
RUN ConnectionStrings__DefaultConnection='Host=localhost;Database=design_time' \
      dotnet ef migrations list --no-connect \
      --project src/Coglatas.Infrastructure \
      --startup-project src/Coglatas.Web \
      --configuration Release --no-build \
    && chown -R app:app /home/app \
    && find src -type d -name obj -prune -exec chown -R app:app {} +

# EF writes project metadata to obj when it resolves the migration and startup projects.
RUN chown -R 1000:1000 /src /home/app /app
USER 1000

CMD ["dotnet", "src/Coglatas.Web/bin/Release/net11.0/Coglatas.Web.dll"]
