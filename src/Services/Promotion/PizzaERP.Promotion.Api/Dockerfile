FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json ./
COPY src/Services/Promotion/ src/Services/Promotion/
COPY src/BuildingBlocks/PizzaERP.Messaging.Kafka/ src/BuildingBlocks/PizzaERP.Messaging.Kafka/
COPY src/BuildingBlocks/PizzaERP.Observability/ src/BuildingBlocks/PizzaERP.Observability/
RUN dotnet publish src/Services/Promotion/PizzaERP.Promotion.Api/PizzaERP.Promotion.Api.csproj -c Release -o /app/publish
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_HTTP_PORTS=8080
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "PizzaERP.Promotion.Api.dll"]
