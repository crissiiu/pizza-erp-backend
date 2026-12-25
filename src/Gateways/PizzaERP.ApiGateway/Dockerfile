# SDK 10 reads slnx; target and runtime remain .NET 8.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json ./
COPY src/BuildingBlocks/PizzaERP.Observability/ src/BuildingBlocks/PizzaERP.Observability/
COPY src/Gateways/PizzaERP.ApiGateway/ src/Gateways/PizzaERP.ApiGateway/
RUN dotnet publish src/Gateways/PizzaERP.ApiGateway/PizzaERP.ApiGateway.csproj -c Release -o /app/publish
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_HTTP_PORTS=8080
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "PizzaERP.ApiGateway.dll"]
