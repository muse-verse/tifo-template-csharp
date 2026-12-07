# SPDX-License-Identifier: MIT-0
FROM mcr.microsoft.com/dotnet/sdk:10.0.404-noble@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
WORKDIR /src
ARG VERSION=0.0.0-dev
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/Service/Service.csproj src/Service/packages.lock.json src/Service/
RUN dotnet restore src/Service/Service.csproj --locked-mode
COPY src/Service/ src/Service/
RUN dotnet publish src/Service/Service.csproj \
    --configuration Release \
    --no-restore \
    -p:InformationalVersion="${VERSION}" \
    --output /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15-noble-chiseled@sha256:9ff147edbb811d8943cef69d05ede5b54f1420e90e3485e2a09150b7ebc0a832
ARG VERSION=0.0.0-dev
WORKDIR /app
COPY --from=build --chown=10001:10001 /app/publish/ ./
ENV DOTNET_EnableDiagnostics=0 \
    SERVICE_VERSION="${VERSION}"
USER 10001:10001
EXPOSE 8080
ENTRYPOINT ["dotnet", "/app/Service.dll"]
