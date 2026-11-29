# COU: the original PriceUpdater (Windows Task Scheduler exe) as a container for cou-server.
# Built and run by cou/price-updater/run.sh.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY PortfolioManager.slnx ./
COPY src/ src/
RUN dotnet publish src/PortfolioManager.PriceUpdater -c Release -o /app

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app ./
ENTRYPOINT ["dotnet", "PortfolioManager.PriceUpdater.dll"]
