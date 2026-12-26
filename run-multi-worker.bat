@echo off
chcp 65001 > nul
cd /d "%~dp0"

echo ============================================================
echo   EventTicketSystem - Competing Consumers (2 BookingWorkers)
echo ============================================================
echo.

echo [1/2] Dang build project BookingWorker (tranh xung dot file khi chay song song)...
dotnet build src/BookingWorker
if errorlevel 1 (
    echo.
    echo [LOI] Build BookingWorker that bai. Vui long kiem tra lai ma nguon!
    pause
    exit /b 1
)

echo.
echo [2/2] Dang mo 2 cua so BookingWorker chay song song tren queue 'booking-requests'...
start "BookingWorker #1 (Competing Consumer)" cmd /k "set Worker__InstanceName=Worker-1&& dotnet run --project src/BookingWorker --no-build"
start "BookingWorker #2 (Competing Consumer)" cmd /k "set Worker__InstanceName=Worker-2&& dotnet run --project src/BookingWorker --no-build"

echo.
echo Da khoi dong 2 Worker: Worker-1 va Worker-2!
echo - Chay .\test-concurrency.ps1 de gui 15 don dong thoi va xem Worker chia tai.
echo - Mo http://localhost:5258/admin.html de xem cot "Worker xu ly" va bieu do phan tai.
echo.

