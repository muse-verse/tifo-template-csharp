# SPDX-License-Identifier: MIT-0
FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:90e7fd8e883c907d946b623372587fbca8c4f89e10823881f38409610c907fde AS build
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

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled@sha256:2721816bf06e13da5a162a9e3ee759ae475697f75730e25cca647976034896e0
ARG VERSION=0.0.0-dev
WORKDIR /app
COPY --from=build --chown=10001:10001 /app/publish/ ./
ENV DOTNET_EnableDiagnostics=0 \
    SERVICE_VERSION="${VERSION}"
USER 10001:10001
EXPOSE 8080
ENTRYPOINT ["dotnet", "/app/Service.dll"]
