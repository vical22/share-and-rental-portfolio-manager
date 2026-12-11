# COU build of the website: the original Dockerfile's steps, with COU branding added to wwwroot BEFORE publishing.
# (.NET serves static files from a list made at publish time, so files swapped in later are ignored.)
# Based on the original Dockerfile with sha256 prefix 15c749b936caa747. cou/update.sh stops if the original changes,
# so this file can be brought back in line with it before rebuilding.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY PortfolioManager.slnx ./
COPY src/ src/
COPY cou/branding/ /cou-branding/
COPY cou/dropzone/ /cou-dropzone/
COPY cou/shortcuts/ /cou-shortcuts/
RUN set -e; W=src/PortfolioManager.Web/wwwroot; \
    test -f $W/js/menu.js; \
    cat /cou-dropzone/dropzone.js >> $W/js/menu.js; \
    cat /cou-dropzone/dropzone.css >> $W/css/site.css; \
    mkdir -p $W/cou; \
    cp /cou-branding/logo-mark.svg $W/cou/logo-mark.svg; \
    cp /cou-branding/favicon.ico $W/favicon.ico; \
    cp /cou-branding/icons/icon-192.png /cou-branding/icons/icon-512.png /cou-branding/icons/apple-touch-icon.png $W/icons/; \
    cat /cou-branding/brand.css >> $W/css/site.css; \
    cat /cou-shortcuts/shortcuts.css >> $W/css/site.css
RUN dotnet publish src/PortfolioManager.Web -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app ./
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "PortfolioManager.Web.dll"]
