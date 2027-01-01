# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY . .

RUN dotnet restore "src/Ledger_and_Inventory_Service/Ledger and Inventory Service.csproj"

RUN dotnet publish "src/Ledger_and_Inventory_Service/Ledger and Inventory Service.csproj" \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

COPY --from=build /app/publish .

ENV ASPNETCORE_HTTP_PORTS=8082

EXPOSE 8082

USER $APP_UID

ENTRYPOINT ["dotnet", "Ledger and Inventory Service.dll"]
