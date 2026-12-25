FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json ./
COPY src/Services/Ordering/ src/Services/Ordering/
COPY src/BuildingBlocks/PizzaERP.Messaging.Kafka/ src/BuildingBlocks/PizzaERP.Messaging.Kafka/
RUN dotnet publish src/Services/Ordering/PizzaERP.Ordering.Api/PizzaERP.Ordering.Api.csproj -c Release -o /app/publish
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_HTTP_PORTS=8080
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "PizzaERP.Ordering.Api.dll"]
