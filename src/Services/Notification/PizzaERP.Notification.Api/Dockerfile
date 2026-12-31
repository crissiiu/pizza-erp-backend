FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /source
COPY global.json Directory.Build.props ./
COPY src/Services/Notification/ src/Services/Notification/
COPY src/BuildingBlocks/PizzaERP.Messaging.Kafka/ src/BuildingBlocks/PizzaERP.Messaging.Kafka/
COPY src/BuildingBlocks/PizzaERP.Observability/ src/BuildingBlocks/PizzaERP.Observability/
RUN dotnet publish -p:RestoreLockedMode=true src/Services/Notification/PizzaERP.Notification.Api/PizzaERP.Notification.Api.csproj -c Release -o /app/publish
FROM mcr.microsoft.com/dotnet/aspnet:8.0@sha256:dccacae9e0e103b5d3ba5fbe442dd8d3316b990cd8f2ec9be0a0ec9db0c0e520
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_HTTP_PORTS=8080
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "PizzaERP.Notification.Api.dll"]
