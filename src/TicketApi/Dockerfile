FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY nuget.config ./
COPY src/Contracts/Contracts.csproj src/Contracts/
COPY src/TicketApi/TicketApi.csproj src/TicketApi/
RUN dotnet restore src/TicketApi/TicketApi.csproj

COPY src/Contracts/ src/Contracts/
COPY src/TicketApi/ src/TicketApi/
RUN dotnet publish src/TicketApi/TicketApi.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
ENTRYPOINT ["dotnet", "TicketApi.dll"]

