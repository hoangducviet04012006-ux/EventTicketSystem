@echo off
chcp 65001 > nul
cd /d "%~dp0"

echo ============================================================
echo   EventTicketSystem - Khoi dong he thong dat ve phan tan
echo ============================================================
echo.

echo [1/4] Dang khoi dong PostgreSQL va RabbitMQ bang Docker Compose...
docker compose -f docker-compose.dev.yml up -d
if errorlevel 1 (
    echo.
    echo [LOI] Khong the chay Docker Compose.
    echo Vui long mo Docker Desktop truoc khi chay lai file run.bat!
    echo.
    pause
    exit /b 1
)

echo.
echo [2/4] Dang cho PostgreSQL va RabbitMQ san sang (5 giay)...
timeout /t 5 /nobreak > nul

echo.
echo [3/4] Dang mo cua so TicketApi va BookingWorker...
start "TicketApi (Port 5258)" cmd /k "set ASPNETCORE_ENVIRONMENT=Development&& set ASPNETCORE_URLS=http://localhost:5258&& dotnet run --project src/TicketApi --no-launch-profile"
start "BookingWorker" cmd /k "dotnet run --project src/BookingWorker"

echo.
echo [4/4] Dang cho API khoi dong (5 giay) va mo trinh duyet...
timeout /t 5 /nobreak > nul
start "" "http://localhost:5258"

echo.
echo Da khoi dong xong!
echo - Web Client:  http://localhost:5258
echo - Swagger UI:  http://localhost:5258/swagger
echo - RabbitMQ UI: http://localhost:15672 (guest / guest)
echo.

