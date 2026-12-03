FROM mcr.microsoft.com/dotnet/sdk:11.0.100@sha256:65f3c7c6a25a239ab3e6719f2896147e7b68242ff2d8818dd70498bde6ef8bea

WORKDIR /src
# Keep local tool resolution and NuGet paths identical at build and runtime.
ENV HOME=/home/app \
    DOTNET_CLI_HOME=/home/app \
    NUGET_PACKAGES=/opt/nuget/packages

COPY . .

RUN mkdir -p src/Coglatas.Web/wwwroot \
    && install -d -o 1000 -g 1000 /app/storage/uploads /app/data/protection-keys \
    && dotnet tool restore \
    && dotnet restore src/Coglatas.Web/Coglatas.Web.csproj \
      --disable-parallel \
      /p:RestoreFallbackFolders=

# Match the standard security runtime image: initialize EF design-time files
# against the restored Release outputs, without rebuilding or contacting a DB.
RUN ConnectionStrings__DefaultConnection='Host=localhost;Database=design_time' \
      dotnet ef migrations list --no-connect \
      --project src/Coglatas.Infrastructure \
      --startup-project src/Coglatas.Web \
      --configuration Release --no-build \
    && chown -R 1000:1000 /home/app \
    && find src -type d -name obj -prune -exec chown -R 1000:1000 {} +

USER 1000

# Fail the image build if the actual non-root runtime cannot resolve the tool,
# load the prebuilt assemblies or write its required EF project metadata.
RUN ConnectionStrings__DefaultConnection='Host=localhost;Database=design_time' \
      dotnet ef migrations list --no-connect \
      --project src/Coglatas.Infrastructure \
      --startup-project src/Coglatas.Web \
      --configuration Release --no-build

CMD ["dotnet", "src/Coglatas.Web/bin/Release/net11.0/Coglatas.Web.dll"]
