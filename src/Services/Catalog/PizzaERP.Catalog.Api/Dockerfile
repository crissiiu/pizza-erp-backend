FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /source
COPY global.json Directory.Build.props ./
COPY Database/ Database/
COPY src/Services/Catalog/ src/Services/Catalog/
COPY src/BuildingBlocks/PizzaERP.Infrastructure.Shared/ src/BuildingBlocks/PizzaERP.Infrastructure.Shared/
COPY src/BuildingBlocks/PizzaERP.SharedKernel/ src/BuildingBlocks/PizzaERP.SharedKernel/
COPY src/BuildingBlocks/PizzaERP.Observability/ src/BuildingBlocks/PizzaERP.Observability/
COPY src/BuildingBlocks/PizzaERP.Messaging.Kafka/ src/BuildingBlocks/PizzaERP.Messaging.Kafka/
RUN dotnet publish -p:RestoreLockedMode=true src/Services/Catalog/PizzaERP.Catalog.Api -c Release -o /app/publish
FROM mcr.microsoft.com/dotnet/aspnet:8.0@sha256:dccacae9e0e103b5d3ba5fbe442dd8d3316b990cd8f2ec9be0a0ec9db0c0e520
WORKDIR /app
COPY --from=build /app/publish .
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet","PizzaERP.Catalog.Api.dll"]
