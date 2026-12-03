# PR-only security runtime consumer. Compile the application ONCE in
# .NET build producer and copy its exact verified binaries into this SDK image.
FROM mcr.microsoft.com/dotnet/sdk:11.0.100@sha256:65f3c7c6a25a239ab3e6719f2896147e7b68242ff2d8818dd70498bde6ef8bea

WORKDIR /src
ENV HOME=/home/app \
    DOTNET_CLI_HOME=/home/app \
    NUGET_PACKAGES=/opt/nuget/packages

COPY . .

# SEC-02 migration requires the local EF CLI and NuGet dependency graph,
# but application compilation must never recur inside this image.
RUN test -s src/Coglatas.Web/bin/Release/net11.0/Coglatas.Web.dll \
    && test -s src/Coglatas.Infrastructure/bin/Release/net11.0/Coglatas.Infrastructure.dll \
    && test -s src/Coglatas.Web/obj/project.assets.json \
    && mkdir -p src/Coglatas.Web/wwwroot \
    && install -d -o app -g app /app/storage/uploads /app/data/protection-keys \
    && dotnet tool restore \
    && dotnet restore src/Coglatas.Web/Coglatas.Web.csproj --disable-parallel /p:RestoreFallbackFolders= \
    && test -s src/Coglatas.Web/bin/Release/net11.0/Coglatas.Web.dll

# Prepare only EF metadata and the app user's tool state for non-root migration.
# The admitted application assemblies and source remain read-only to that user.
RUN ConnectionStrings__DefaultConnection='Host=localhost;Database=design_time' \
      dotnet ef migrations list --no-connect \
      --project src/Coglatas.Infrastructure \
      --startup-project src/Coglatas.Web \
      --configuration Release --no-build \
    && chown -R app:app /home/app \
    && find src -type d -name obj -prune -exec chown -R app:app {} +

USER app

RUN ConnectionStrings__DefaultConnection='Host=localhost;Database=design_time' \
      dotnet ef migrations list --no-connect \
      --project src/Coglatas.Infrastructure \
      --startup-project src/Coglatas.Web \
      --configuration Release --no-build

CMD ["dotnet", "src/Coglatas.Web/bin/Release/net11.0/Coglatas.Web.dll"]
