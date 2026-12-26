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
echo [2/4] Dang build solution va cho PostgreSQL / RabbitMQ san sang...
dotnet build EventTicketSystem.sln
if errorlevel 1 (
    echo.
    echo [LOI] Build solution that bai!
    pause
    exit /b 1
)
timeout /t 5 /nobreak > nul

echo.
echo [3/4] Dang mo cua so TicketApi (Port 5258) va BookingWorker...
start "TicketApi (Port 5258)" cmd /k "set ASPNETCORE_ENVIRONMENT=Development&& set ASPNETCORE_URLS=http://localhost:5258&& dotnet run --project src/TicketApi --no-build --no-launch-profile"
start "BookingWorker (Worker-Main)" cmd /k "set Worker__InstanceName=Worker-Main&& dotnet run --project src/BookingWorker --no-build"

echo.
echo [4/4] Dang cho API khoi dong (5 giay) va mo trinh duyet...
timeout /t 5 /nobreak > nul
start "" "http://localhost:5258"

echo.
echo Da khoi dong xong!
echo - Web Client (Customer): http://localhost:5258
echo - Admin Portal (SaaS)  : http://localhost:5258/admin.html
echo - Swagger UI           : http://localhost:5258/swagger
echo - RabbitMQ UI          : http://localhost:15672 (guest / guest)
echo - Health Check         : http://localhost:5258/health
echo.
echo Goi y: Chay run-multi-worker.bat neu muon demo 2 Worker song song (Competing Consumers).
echo.
