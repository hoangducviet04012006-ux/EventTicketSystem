FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY nuget.config ./
COPY src/Contracts/Contracts.csproj src/Contracts/
COPY src/BookingWorker/BookingWorker.csproj src/BookingWorker/
RUN dotnet restore src/BookingWorker/BookingWorker.csproj

COPY src/Contracts/ src/Contracts/
COPY src/BookingWorker/ src/BookingWorker/
RUN dotnet publish src/BookingWorker/BookingWorker.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "BookingWorker.dll"]

