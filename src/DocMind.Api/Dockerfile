FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /source
COPY src/DocMind.Api/DocMind.Api.csproj src/DocMind.Api/
COPY src/DocMind.Application/DocMind.Application.csproj src/DocMind.Application/
COPY src/DocMind.Domain/DocMind.Domain.csproj src/DocMind.Domain/
COPY src/DocMind.Infrastructure/DocMind.Infrastructure.csproj src/DocMind.Infrastructure/
RUN dotnet restore src/DocMind.Api/DocMind.Api.csproj
COPY src/ src/
RUN dotnet publish src/DocMind.Api/DocMind.Api.csproj --configuration Release \
    --no-restore --output /publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS runtime
ARG INSTALL_LIBREOFFICE=false
ARG INSTALL_POPPLER=false
USER root
RUN set -eu; \
    apt-get update; \
    set -- curl; \
    if [ "$INSTALL_LIBREOFFICE" = "true" ]; then set -- "$@" libreoffice-writer fonts-dejavu-core; fi; \
    if [ "$INSTALL_POPPLER" = "true" ]; then set -- "$@" poppler-utils; fi; \
    apt-get install --yes --no-install-recommends "$@"; \
    rm -rf /var/lib/apt/lists/*; \
    install -d -o "$APP_UID" /var/lib/docmind/objects /var/lib/docmind/staging /var/lib/docmind/ocr /var/lib/docmind/logs

WORKDIR /opt/docmind/src/DocMind.Api
COPY --from=build /publish/ ./
COPY docs/sample-docs/ /opt/docmind/docs/sample-docs/
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Storage__LocalRoot=/var/lib/docmind/objects \
    Ingestion__StagingPath=/var/lib/docmind/staging \
    OcrStorage__PageStorePath=/var/lib/docmind/ocr
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "DocMind.Api.dll"]
