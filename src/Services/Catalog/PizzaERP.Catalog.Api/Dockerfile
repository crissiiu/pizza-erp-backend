FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json ./
COPY Database/ Database/
COPY src/Services/Catalog/ src/Services/Catalog/
COPY src/BuildingBlocks/PizzaERP.Infrastructure.Shared/ src/BuildingBlocks/PizzaERP.Infrastructure.Shared/
COPY src/BuildingBlocks/PizzaERP.SharedKernel/ src/BuildingBlocks/PizzaERP.SharedKernel/
COPY src/BuildingBlocks/PizzaERP.Observability/ src/BuildingBlocks/PizzaERP.Observability/
RUN dotnet publish src/Services/Catalog/PizzaERP.Catalog.Api -c Release -o /app/publish
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/publish .
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet","PizzaERP.Catalog.Api.dll"]
