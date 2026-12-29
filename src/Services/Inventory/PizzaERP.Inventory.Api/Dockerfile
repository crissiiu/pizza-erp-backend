FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json ./
COPY src/BuildingBlocks/PizzaERP.Observability/ src/BuildingBlocks/PizzaERP.Observability/
COPY src/BuildingBlocks/PizzaERP.Messaging.Kafka/ src/BuildingBlocks/PizzaERP.Messaging.Kafka/
COPY src/Services/Inventory/ src/Services/Inventory/
RUN dotnet publish src/Services/Inventory/PizzaERP.Inventory.Api/PizzaERP.Inventory.Api.csproj -c Release -o /app/publish
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_HTTP_PORTS=8080
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "PizzaERP.Inventory.Api.dll"]
